"""Alerts on a friend's (or a relative's) phone or computer: "Adam is calling", "Adam: wanna play?".

The friend's page asks once; after that their browser's own push service (Google, Mozilla, Apple or Microsoft) wakes it up
even when the page is closed. Each alert is encrypted for that one browser (RFC 8291), so the push service sees only that
something was sent. On an iPhone this works once the page has been added to the Home Screen.
"""
from __future__ import annotations

import base64
import json
import logging
import os
import struct
import time
from concurrent.futures import ThreadPoolExecutor
from urllib.parse import urlsplit

import httpx
import jwt
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.hkdf import HKDF

from .db import DB

log = logging.getLogger("kidspc.webpush")
KEY = "webpush_key"      # kv: the hub's own key pair (VAPID), made the first time it is needed
MAX_PER_PERSON = 8       # phones, laptops and browsers one friend can have alerts on
# The hub posts to an address the friend's browser gave it, so only the real push services are taken: never a machine at home.
HOSTS = ("fcm.googleapis.com", "updates.push.services.mozilla.com", "web.push.apple.com")
HOST_ENDS = (".push.apple.com", ".notify.windows.com", ".push.services.mozilla.com")
_pool = ThreadPoolExecutor(max_workers=4, thread_name_prefix="webpush")   # sending never holds up a message or a call


def b64(b: bytes) -> str:
    return base64.urlsafe_b64encode(b).rstrip(b"=").decode()


def unb64(s: str) -> bytes:
    return base64.urlsafe_b64decode(s + "=" * (-len(s) % 4))


def _raw(pub: ec.EllipticCurvePublicKey) -> bytes:
    return pub.public_bytes(serialization.Encoding.X962, serialization.PublicFormat.UncompressedPoint)


def _key(db: DB) -> ec.EllipticCurvePrivateKey:
    row = db.one("SELECT value FROM kv WHERE key=?", (KEY,))
    if not row:
        pem = ec.generate_private_key(ec.SECP256R1()).private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
                                                                   serialization.NoEncryption()).decode()
        db.x("INSERT OR IGNORE INTO kv(key,value) VALUES(?,?)", (KEY, pem))
        row = db.one("SELECT value FROM kv WHERE key=?", (KEY,))
    return serialization.load_pem_private_key(row["value"].encode(), None)


def public_key(db: DB) -> str:
    return b64(_raw(_key(db).public_key()))


def good_endpoint(url: str) -> bool:
    try:
        u = urlsplit(url)
        return u.scheme == "https" and u.port in (None, 443) and not u.username and bool(u.hostname) and \
            (u.hostname in HOSTS or u.hostname.endswith(HOST_ENDS))
    except ValueError:
        return False


def encrypt(data: bytes, p256dh: str, auth: str, _priv: ec.EllipticCurvePrivateKey | None = None, _salt: bytes | None = None) -> bytes:
    """aes128gcm body for one browser (RFC 8188 and 8291). The two underscore arguments are for the RFC's test vector."""
    theirs, secret = unb64(p256dh), unb64(auth)
    priv = _priv or ec.generate_private_key(ec.SECP256R1())
    salt = _salt or os.urandom(16)
    ours = _raw(priv.public_key())
    shared = priv.exchange(ec.ECDH(), ec.EllipticCurvePublicKey.from_encoded_point(ec.SECP256R1(), theirs))

    def hkdf(salt: bytes, ikm: bytes, info: bytes, n: int) -> bytes:
        return HKDF(hashes.SHA256(), n, salt, info).derive(ikm)
    ikm = hkdf(secret, shared, b"WebPush: info\x00" + theirs + ours, 32)
    cek, nonce = hkdf(salt, ikm, b"Content-Encoding: aes128gcm\x00", 16), hkdf(salt, ikm, b"Content-Encoding: nonce\x00", 12)
    return salt + struct.pack("!IB", 4096, len(ours)) + ours + AESGCM(cek).encrypt(nonce, data + b"\x02", None)


def subscribe(db: DB, person: str, link: str, endpoint: str, p256dh: str, auth: str) -> None:
    encrypt(b"x", p256dh, auth)   # a broken key fails here, not at the first call
    db.x("""INSERT INTO friend_alerts(person,link,endpoint,p256dh,auth) VALUES(?,?,?,?,?)
            ON CONFLICT(endpoint) DO UPDATE SET person=excluded.person, link=excluded.link, p256dh=excluded.p256dh, auth=excluded.auth""",
         (person, link, endpoint, p256dh, auth))
    db.x("""DELETE FROM friend_alerts WHERE person=? AND id NOT IN (SELECT id FROM friend_alerts WHERE person=? ORDER BY id DESC LIMIT ?)""",
         (person, person, MAX_PER_PERSON))


def unsubscribe(db: DB, person: str, endpoint: str) -> None:
    db.x("DELETE FROM friend_alerts WHERE person=? AND endpoint=?", (person, endpoint))


def has_alerts(db: DB, person: str) -> bool:
    return bool(db.one("SELECT 1 FROM friend_alerts WHERE person=? LIMIT 1", (person,)))


def _post(url: str, headers: dict, body: bytes) -> int:
    return httpx.post(url, headers=headers, content=body, timeout=10).status_code


def _send(db: DB, sub: dict, data: dict, ttl: int, contact: str) -> None:
    try:
        u = urlsplit(sub["endpoint"])
        token = jwt.encode({"aud": f"{u.scheme}://{u.netloc}", "exp": int(time.time()) + 12 * 3600, "sub": contact}, _key(db), "ES256")
        status = _post(sub["endpoint"], {"authorization": f"vapid t={token}, k={public_key(db)}", "content-encoding": "aes128gcm",
                                         "content-type": "application/octet-stream", "ttl": str(ttl), "urgency": "high"},
                       encrypt(json.dumps(data).encode(), sub["p256dh"], sub["auth"]))
        if status in (404, 410):   # they switched alerts off in the browser, or removed it
            db.x("DELETE FROM friend_alerts WHERE id=?", (sub["id"],))
        elif status >= 400:
            log.warning("a friend's alert was refused by %s: %s", u.hostname, status)
    except Exception as e:   # an alert that doesn't go out never breaks the call or message it is about
        log.warning("a friend's alert didn't go out: %s", type(e).__name__)


def alert(db: DB, person: str, contact: str, title: str, body: str, *, tag: str, hash: str = "", call: int = 0, ttl: int = 24 * 3600) -> None:
    """One alert to everything this person has alerts on. `contact` is the hub's own public address (the push services want one).
    `call` is the ringing call it is about, which gives the alert its Answer button."""
    if not contact.startswith("https://"):
        contact = "https://localhost"
    for sub in db.q("SELECT * FROM friend_alerts WHERE person=?", (person,)):
        data = {"title": title, "body": body[:200], "tag": tag, "url": f"/join/{sub['link']}{hash}", "link": sub["link"], "call": call}
        _pool.submit(_send, db, sub, data, ttl, contact)
