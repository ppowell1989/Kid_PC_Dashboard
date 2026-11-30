"""Read each kid's own Gmail through Google's Gmail API, for the sign-in codes his game accounts email him.

Why not IMAP: a supervised (Family Link) Gmail for an under-13 can't make app passwords or turn on IMAP, and
can't forward mail. Google sign-in still works: a parent signs in as the kid once on the dashboard and allows
read-only access. The hub then keeps only Google's refresh token for that kid (kv "gmail"), never a password.

Each family brings its own Google OAuth client (a free Google Cloud project, "Desktop app" type), because
Google only lets a verified app read Gmail for the public. Pasting the client's id and secret is the one-time
setup; docs/EMAIL-CODES.md has the steps. With the app left unverified, Google shows a warning on the consent
screen and allows up to 100 accounts, which is plenty for a family.

The consent screen sends the browser back to http://localhost, which doesn't load on a phone. That's fine: the
parent copies the address from the address bar and pastes it on the dashboard, and the hub takes the code
from it (the same trick Google's own command-line tools use since the copy-the-code flow was retired).

Messages read go through the same parser and `mail` table as the IMAP mailbox (mailcodes.py).
"""
from __future__ import annotations

import base64
import hashlib
import json
import logging
import secrets
import time
from urllib.parse import parse_qs, urlencode, urlparse

import httpx

from . import mailcodes
from .db import DB

log = logging.getLogger("hub.gmail")

KEY = "gmail"
AUTH_URL = "https://accounts.google.com/o/oauth2/v2/auth"
TOKEN_URL = "https://oauth2.googleapis.com/token"
REVOKE_URL = "https://oauth2.googleapis.com/revoke"
API = "https://gmail.googleapis.com/gmail/v1/users/me"
SCOPE = "https://www.googleapis.com/auth/gmail.readonly"
REDIRECT = "http://localhost"
LOOK_BACK = "newer_than:2d"
PAGE = 25
TIMEOUT = 20


class GmailError(Exception):
    """Something a parent can read."""


def load(db: DB) -> dict:
    row = db.one("SELECT value FROM kv WHERE key=?", (KEY,))
    cfg = {"client_id": "", "client_secret": "", "kids": {}, **(json.loads(row["value"]) if row else {})}
    return cfg


def save(db: DB, cfg: dict) -> None:
    db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", (KEY, json.dumps(cfg)))


def has_client(cfg: dict) -> bool:
    return bool(cfg.get("client_id") and cfg.get("client_secret"))


def view(cfg: dict) -> dict:
    """What the dashboard may see: no secrets, no tokens."""
    return {"client": has_client(cfg), "client_id": cfg.get("client_id", ""),
            "kids": {k: {"email": v.get("email", ""), "error": v.get("error", ""), "checked_at": v.get("checked_at", 0)}
                     for k, v in cfg["kids"].items() if v.get("refresh_token")}}


def read_client(text: str) -> tuple[str, str]:
    """Accept the client JSON Google lets you download, or "id secret" pasted as two pieces."""
    text = (text or "").strip()
    if text.startswith("{"):
        try:
            j = json.loads(text)
        except ValueError:
            raise GmailError("That isn't the file Google gave you. Paste the whole client_secret JSON, or the ID and secret.") from None
        j = j.get("installed") or j.get("web") or j
        cid, sec = j.get("client_id", ""), j.get("client_secret", "")
    else:
        parts = text.replace(",", " ").split()
        cid, sec = (parts + ["", ""])[:2]
    if not cid.endswith(".apps.googleusercontent.com") or not sec:
        raise GmailError("Paste the Client ID (it ends in .apps.googleusercontent.com) and the Client secret.")
    return cid, sec


# ---------------------------------------------------------------- sign-in

_pending: dict[str, dict] = {}       # state -> {kid, verifier, at}


def start(cfg: dict, kid_id: str, hint: str = "") -> str:
    if not has_client(cfg):
        raise GmailError("Add your Google client first.")
    for s, p in list(_pending.items()):
        if time.time() - p["at"] > 1800:
            _pending.pop(s, None)
    verifier = secrets.token_urlsafe(48)
    state = secrets.token_urlsafe(16)
    _pending[state] = {"kid": kid_id, "verifier": verifier, "at": time.time()}
    q = {"client_id": cfg["client_id"], "redirect_uri": REDIRECT, "response_type": "code", "scope": SCOPE,
         "access_type": "offline", "prompt": "consent select_account", "state": state,
         "code_challenge": base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).rstrip(b"=").decode(),
         "code_challenge_method": "S256"}
    if hint:
        q["login_hint"] = hint
    return f"{AUTH_URL}?{urlencode(q)}"


def code_from(pasted: str) -> tuple[str, str]:
    """(code, state) from the localhost address the browser ended on."""
    u = urlparse(pasted.strip())
    q = parse_qs(u.query)
    if q.get("error"):
        raise GmailError({"access_denied": "Google said no: access wasn't allowed. If it was a supervised account, "
                          "the parent may need to allow the app in Family Link."}.get(q["error"][0], f"Google said: {q['error'][0]}"))
    if not q.get("code"):
        raise GmailError("That address has no code in it. Copy the whole address from the page that wouldn't load (it starts with http://localhost).")
    return q["code"][0], (q.get("state") or [""])[0]


async def finish(db: DB, pasted: str, client: httpx.AsyncClient | None = None) -> dict:
    code, state = code_from(pasted)
    p = _pending.pop(state, None)
    if not p:
        raise GmailError("That sign-in is too old or was already used. Press Connect again.")
    cfg = load(db)
    async with (client or httpx.AsyncClient(timeout=TIMEOUT)) as c:
        r = await c.post(TOKEN_URL, data={"client_id": cfg["client_id"], "client_secret": cfg["client_secret"], "code": code,
                                          "code_verifier": p["verifier"], "grant_type": "authorization_code", "redirect_uri": REDIRECT})
        if r.status_code != 200:
            raise GmailError(f"Google wouldn't swap the code: {_why(r)}")
        tok = r.json()
        if SCOPE not in tok.get("scope", SCOPE):
            raise GmailError("Gmail access wasn't ticked on Google's screen. Press Connect again and tick it.")
        if not tok.get("refresh_token"):
            raise GmailError("Google didn't give the hub a lasting sign-in. Remove the app at myaccount.google.com/connections and connect again.")
        prof = await c.get(f"{API}/profile", headers={"Authorization": f"Bearer {tok['access_token']}"})
        email = prof.json().get("emailAddress", "") if prof.status_code == 200 else ""
    cfg = load(db)
    cfg["kids"][p["kid"]] = {"email": email.lower(), "refresh_token": tok["refresh_token"], "access_token": tok["access_token"],
                             "expires_at": time.time() + int(tok.get("expires_in", 3600)) - 60, "seen": [], "error": "", "checked_at": 0}
    save(db, cfg)
    return {"kid_id": p["kid"], "email": email.lower()}


async def unlink(db: DB, kid_id: str, client: httpx.AsyncClient | None = None) -> None:
    cfg = load(db)
    k = cfg["kids"].pop(kid_id, None)
    save(db, cfg)
    if k and k.get("refresh_token"):
        try:
            async with (client or httpx.AsyncClient(timeout=TIMEOUT)) as c:
                await c.post(REVOKE_URL, data={"token": k["refresh_token"]})
        except httpx.HTTPError:
            pass


def _why(r: httpx.Response) -> str:
    try:
        j = r.json()
        e = j.get("error")
        return (j.get("error_description") or (e.get("message") if isinstance(e, dict) else e) or r.text)[:200]
    except ValueError:
        return f"HTTP {r.status_code}"


# ---------------------------------------------------------------- reading

async def _token(c: httpx.AsyncClient, cfg: dict, k: dict) -> str:
    if k.get("access_token") and k.get("expires_at", 0) > time.time():
        return k["access_token"]
    r = await c.post(TOKEN_URL, data={"client_id": cfg["client_id"], "client_secret": cfg["client_secret"],
                                      "refresh_token": k["refresh_token"], "grant_type": "refresh_token"})
    if r.status_code != 200:
        why = _why(r)
        if "invalid_grant" in r.text:
            why = ("Google ended the hub's sign-in (the app may be in Testing, which expires every 7 days, "
                   "or the password was changed). Press Connect again.")
        raise GmailError(why)
    j = r.json()
    k["access_token"], k["expires_at"] = j["access_token"], time.time() + int(j.get("expires_in", 3600)) - 60
    return k["access_token"]


async def check_kid(db: DB, cfg: dict, kid_id: str, client: httpx.AsyncClient) -> int:
    k = cfg["kids"][kid_id]
    tok = await _token(client, cfg, k)
    h = {"Authorization": f"Bearer {tok}"}
    r = await client.get(f"{API}/messages", params={"q": LOOK_BACK, "maxResults": PAGE, "includeSpamTrash": "false"}, headers=h)
    if r.status_code != 200:
        raise GmailError(f"Gmail said: {_why(r)}")
    seen = set(k.get("seen", []))
    new = 0
    for m in r.json().get("messages", []):
        if m["id"] in seen:
            continue
        g = await client.get(f"{API}/messages/{m['id']}", params={"format": "raw"}, headers=h)
        if g.status_code != 200:
            continue
        raw = base64.urlsafe_b64decode(g.json()["raw"] + "==")
        msg = mailcodes.parse(raw)
        msg["message_id"] = msg["message_id"] or f"gmail:{m['id']}"
        if not db.one("SELECT 1 FROM mail WHERE kid_id=? AND message_id=?", (kid_id, msg["message_id"])):
            db.x("""INSERT INTO mail(kid_id,service,sender,subject,code,body,message_id,uid,at) VALUES(?,?,?,?,?,?,?,0,?)""",
                 (kid_id, msg["service"], msg["sender"], msg["subject"], msg["code"], msg["body"], msg["message_id"], msg["at"]))
            new += 1
        seen.add(m["id"])
    k["seen"] = [m["id"] for m in r.json().get("messages", [])][:PAGE * 2] or list(seen)[-PAGE * 2:]
    return new


async def check(db: DB, client: httpx.AsyncClient | None = None) -> None:
    """Check every linked kid. Errors are saved per kid for the dashboard; nothing raises."""
    cfg = load(db)
    if not has_client(cfg) or not any(v.get("refresh_token") for v in cfg["kids"].values()):
        return
    async with (client or httpx.AsyncClient(timeout=TIMEOUT)) as c:
        for kid_id, k in cfg["kids"].items():
            if not k.get("refresh_token"):
                continue
            try:
                await check_kid(db, cfg, kid_id, c)
                k["error"] = ""
            except GmailError as e:
                k["error"] = str(e)
            except (httpx.HTTPError, KeyError, ValueError) as e:
                log.warning("gmail check for %s failed: %r", kid_id, e)
                k["error"] = f"Couldn't reach Gmail: {e}"
            k["checked_at"] = time.time()
    fresh = load(db)                     # keep a link or unlink made meanwhile
    for kid_id, k in cfg["kids"].items():
        if kid_id in fresh["kids"] and fresh["kids"][kid_id].get("refresh_token") == k.get("refresh_token"):
            fresh["kids"][kid_id] = k
    save(db, fresh)
