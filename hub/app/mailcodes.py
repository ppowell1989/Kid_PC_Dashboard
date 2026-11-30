"""Sign-in codes: the codes Steam, Battle.net, Epic and the rest email to the kids' accounts, shown to parents.

A parent links one mailbox over IMAP (Gmail, iCloud, Yahoo, Fastmail... with an app password). It can be a
parent's own mailbox: the hub only ever reads mail sent to the kids' own addresses (e.g. dad+adam@gmail.com),
which the parent lists per kid. Everything else in the mailbox is never fetched.

What the hub keeps, in the `mail` table on this box: who sent it, the subject, the code it found, and the text
of the message (so a parent can open it). It goes after the "Account emails" retention window (14 days by
default). The app password sits in kv "mailcodes" on this box only.

Codes are for parents. The kids are under 13 and a code can also reset a password, so nothing shows on a
kid's PC unless a parent presses "Show on his PC" (that sends an ordinary parent message).
"""
from __future__ import annotations

import asyncio
import email
import email.policy
import html as htmllib
import imaplib
import json
import logging
import re
import socket
import ssl
import time
from datetime import datetime, timedelta, timezone
from email.utils import getaddresses, parseaddr, parsedate_to_datetime

from .db import DB

log = logging.getLogger("hub.mailcodes")

KEY = "mailcodes"
POLL_SECONDS = 30          # in the background while linked
FRESH_SECONDS = 15        # a parent looking at the dashboard: check again if the last look is older than this
CODE_MINUTES = 15          # how long a code counts as "just arrived" on Home
FIRST_LOOK_DAYS = 2        # on first link, read back this far
BODY_MAX = 20000
TIMEOUT = 20

# Mail providers that take an app password over IMAP. Outlook/Hotmail turned that off (OAuth only).
SERVERS = {
    "gmail.com": "imap.gmail.com", "googlemail.com": "imap.gmail.com",
    "icloud.com": "imap.mail.me.com", "me.com": "imap.mail.me.com", "mac.com": "imap.mail.me.com",
    "yahoo.com": "imap.mail.yahoo.com", "aol.com": "imap.aol.com",
    "fastmail.com": "imap.fastmail.com", "fastmail.fm": "imap.fastmail.com",
    "proton.me": "127.0.0.1", "protonmail.com": "127.0.0.1",   # Proton Mail Bridge on this box
}
NO_IMAP = {"outlook.com", "hotmail.com", "live.com", "msn.com"}

# sender domain -> the name a parent knows it by
SERVICES = [
    ("epicgames.com", "Epic Games"), ("unrealengine.com", "Epic Games"),
    ("steampowered.com", "Steam"), ("steamcommunity.com", "Steam"), ("valvesoftware.com", "Steam"),
    ("battle.net", "Battle.net"), ("blizzard.com", "Battle.net"),
    ("xbox.com", "Microsoft"), ("microsoft.com", "Microsoft"), ("live.com", "Microsoft"), ("microsoftonline.com", "Microsoft"),
    ("nintendo.com", "Nintendo"), ("nintendo.net", "Nintendo"), ("accounts.nintendo.com", "Nintendo"),
    ("playstation.com", "PlayStation"), ("sony.com", "PlayStation"),
    ("ea.com", "EA"), ("ubisoft.com", "Ubisoft"), ("roblox.com", "Roblox"), ("minecraft.net", "Minecraft"),
    ("mojang.com", "Minecraft"), ("riotgames.com", "Riot"), ("discord.com", "Discord"), ("google.com", "Google"),
    ("accounts.google.com", "Google"), ("apple.com", "Apple"), ("gog.com", "GOG"), ("skylight", "Skylight"),
]

DEFAULTS = {"host": "", "port": 993, "user": "", "password": "", "folder": "INBOX", "kids": {}, "last_uid": 0,
            "uidvalidity": "", "checked_at": 0, "error": ""}


class MailError(Exception):
    """Something a parent can read."""


def load(db: DB) -> dict:
    row = db.one("SELECT value FROM kv WHERE key=?", (KEY,))
    cfg = {**DEFAULTS, **(json.loads(row["value"]) if row else {})}
    cfg["kids"] = {k: [a.lower() for a in v if a] for k, v in (cfg.get("kids") or {}).items()}
    return cfg


def save(db: DB, cfg: dict) -> None:
    db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", (KEY, json.dumps(cfg)))


def linked(cfg: dict) -> bool:
    return bool(cfg.get("host") and cfg.get("user") and cfg.get("password"))


def server_for(address: str) -> str:
    domain = address.rsplit("@", 1)[-1].lower().strip()
    if domain in NO_IMAP:
        raise MailError("Outlook and Hotmail don't let other apps read mail with a password any more. "
                        "Use a Gmail, iCloud or Yahoo address, or forward the kids' mail to one.")
    return SERVERS.get(domain, f"imap.{domain}")


def suggest_addresses(user: str, kids: list[tuple[str, str]]) -> dict[str, list[str]]:
    """For dad@gmail.com: dad+adam@gmail.com for Adam. Gmail, iCloud, Yahoo and Fastmail all deliver plus addresses."""
    if "@" not in user:
        return {}
    local, domain = user.lower().split("@", 1)
    local = local.split("+", 1)[0]
    return {kid_id: [f"{local}+{re.sub(r'[^a-z0-9]', '', name.lower())}@{domain}"] for kid_id, name in kids}


def service_for(sender: str) -> str:
    addr = parseaddr(sender)[1].lower()
    domain = addr.rsplit("@", 1)[-1]
    for d, name in SERVICES:
        if domain == d or domain.endswith("." + d) or (d == "skylight" and "skylight" in domain):
            return name
    name = parseaddr(sender)[0].strip()
    return name or domain


# ---------------------------------------------------------------- reading a message

def _text(msg: email.message.EmailMessage) -> str:
    plain = msg.get_body(preferencelist=("plain",))
    if plain is not None:
        try:
            t = plain.get_content()
            if t.strip():
                return t
        except (LookupError, UnicodeError):
            pass
    html = msg.get_body(preferencelist=("html",))
    if html is None:
        return ""
    try:
        return html_to_text(html.get_content())
    except (LookupError, UnicodeError):
        return ""


def html_to_text(h: str) -> str:
    h = re.sub(r"(?is)<(script|style|head)[^>]*>.*?</\1>", " ", h)
    h = re.sub(r"(?i)<br\s*/?>|</(p|div|tr|td|h\d|li|table)>", "\n", h)
    h = re.sub(r"<[^>]+>", " ", h)
    h = htmllib.unescape(h)
    h = re.sub(r"[ \t ​﻿]+", " ", h)
    return re.sub(r"\n\s*\n+", "\n\n", h).strip()


def tidy(t: str) -> str:
    """Drop layout leftovers (table pipes, empty link brackets, runs of blank lines) so the text reads on a phone."""
    t = re.sub(r"\[\]\([^)]*\)", "", t)
    lines = [ln.strip().strip("|").strip() for ln in t.replace("\r", "").split("\n")]
    t = "\n".join(lines)
    return re.sub(r"\n{3,}", "\n\n", t).strip()


KEYWORDS = re.compile(r"(?i)(code|passcode|pin\b|one[- ]time|verif|security|two[- ]factor|2fa|log ?in|sign ?in)")
CODE = re.compile(r"(?<![A-Za-z0-9\-/=.#])([A-Z0-9]{4,8}|\d{3}[ -]\d{3}|\d{4}[ -]\d{4})(?![A-Za-z0-9\-/=@])")
NOT_CODES = {"HTTP", "HTTPS", "HTML", "STEAM", "EPIC", "GAMES", "CODE", "CODES", "NOTE", "PIN", "USA", "VALVE", "LOGIN",
             "XBOX", "BATTLE", "ACCOUNT", "EMAIL", "HELLO", "LLC", "INC", "FAQ", "ESRB", "NEW", "YOUR", "THIS", "HERE",
             "BLIZZARD", "SIGN", "VERIFY", "SECURITY", "GUARD", "NINTENDO", "ROBLOX", "TEAM", "PASSWORD", "CHANGE"}


def find_code(subject: str, text: str) -> str:
    """The verification code in a message, or "" if it has none. Codes sit a little after a word like "code"
    or "verify": Battle.net's RJ6VBV, Steam Guard's F7K2Q, Epic's 6 digits, Microsoft's 7 digits."""
    body = text.replace("*", " ")
    hay = f"{subject}\n{body}"
    if not KEYWORDS.search(hay):
        return ""
    best = None
    for m in KEYWORDS.finditer(hay):
        window = hay[m.end(): m.end() + 260]
        for c in CODE.finditer(window):
            tok = c.group(1)
            if tok in NOT_CODES or not _codeish(tok):
                continue
            if re.fullmatch(r"(19|20)\d\d", tok):        # a year
                continue
            score = c.start() + (0 if _alone(window, c) else 120)
            if best is None or score < best[0]:
                best = (score, tok)
            break
    return best[1] if best else ""


def _codeish(tok: str) -> bool:
    t = tok.replace(" ", "").replace("-", "")
    if t.isdigit():
        return 4 <= len(t) <= 8
    if t.isalpha():          # all letters: only a code if it stands alone and isn't a word we know (checked by caller)
        return len(t) in (5, 6) and t.isupper()
    return t.isupper() or t.isdigit() or any(ch.isdigit() for ch in t)


def _alone(window: str, m: re.Match) -> bool:
    """The code is on a line of its own (how most services print it)."""
    line_start = window.rfind("\n", 0, m.start()) + 1
    line_end = window.find("\n", m.end())
    line = window[line_start: line_end if line_end >= 0 else len(window)]
    return line.strip(" |:\t\r") == m.group(1)


def parse(raw: bytes) -> dict:
    msg = email.message_from_bytes(raw, policy=email.policy.default)
    subject = str(msg.get("subject", "") or "").strip()
    sender = str(msg.get("from", "") or "")
    to = []
    for h in ("to", "cc", "delivered-to", "x-original-to"):
        for v in msg.get_all(h) or []:
            to += [a.lower() for _, a in getaddresses([str(v)]) if a]
    try:
        at = parsedate_to_datetime(str(msg.get("date"))).astimezone(timezone.utc)
    except (TypeError, ValueError):
        at = datetime.now(timezone.utc)
    text = tidy(_text(msg))
    return {"subject": subject[:300], "sender": sender[:300], "service": service_for(sender), "to": to,
            "at": at.isoformat(timespec="seconds"), "code": find_code(subject, text),
            "body": text[:BODY_MAX], "message_id": str(msg.get("message-id", "") or "")[:300]}


def kid_for(to: list[str], kids: dict[str, list[str]]) -> str | None:
    for kid_id, addrs in kids.items():
        if any(a in addrs for a in to):
            return kid_id
    return None


# ---------------------------------------------------------------- IMAP

def _connect(cfg: dict) -> imaplib.IMAP4:
    try:
        if cfg["host"] in ("127.0.0.1", "localhost"):          # Proton Bridge and friends: local, STARTTLS
            box = imaplib.IMAP4(cfg["host"], int(cfg.get("port") or 1143), timeout=TIMEOUT)
            box.starttls(ssl_context=ssl._create_unverified_context())   # the bridge's own certificate, on this box
        else:
            box = imaplib.IMAP4_SSL(cfg["host"], int(cfg.get("port") or 993), timeout=TIMEOUT)
    except (OSError, socket.timeout, imaplib.IMAP4.error) as e:
        raise MailError(f"Can't reach {cfg['host']}: {e}") from None
    try:
        box.login(cfg["user"], cfg["password"])
    except imaplib.IMAP4.error as e:
        try:
            box.logout()
        except Exception:
            pass
        msg = str(e)
        if "Application-specific password" in msg or "AUTHENTICATIONFAILED" in msg or "Invalid credentials" in msg:
            raise MailError("The mail server said no to that email and app password. Make a new app password and try again.") from None
        raise MailError(f"Sign-in to the mailbox didn't work: {msg}") from None
    return box


def _search(box: imaplib.IMAP4, cfg: dict, addrs: list[str], since_uid: int) -> list[bytes]:
    """UIDs of mail sent to the kids' addresses only. Gmail's own search sees plus addresses reliably;
    other servers get a plain IMAP TO/CC search."""
    uids: set[bytes] = set()
    since = (datetime.now(timezone.utc) - timedelta(days=FIRST_LOOK_DAYS)).strftime("%d-%b-%Y")
    typ, caps = box.capability()
    gmail = b"X-GM-EXT-1" in b" ".join(caps or [])
    rng = f"{since_uid + 1}:*"
    if gmail:
        q = "{" + " ".join(f"to:{a} deliveredto:{a} cc:{a}" for a in addrs) + "} newer_than:%dd" % FIRST_LOOK_DAYS
        typ, data = box.uid("SEARCH", "UID", rng, "X-GM-RAW", _quote(q))
        if typ == "OK" and data and data[0]:
            uids.update(data[0].split())
    else:
        for a in addrs:
            for field in ("TO", "CC"):
                typ, data = box.uid("SEARCH", "UID", rng, "SINCE", since, field, _quote(a))
                if typ == "OK" and data and data[0]:
                    uids.update(data[0].split())
    # "n:*" always returns the newest message, even when it is older than n
    return sorted((u for u in uids if int(u) > since_uid), key=int)


def _quote(s: str) -> str:
    return '"' + s.replace("\\", "\\\\").replace('"', '\\"') + '"'


def fetch_new(cfg: dict) -> tuple[list[dict], int, str]:
    """Connect, read mail to the kids' addresses that arrived since last_uid. Returns (messages, new last_uid,
    uidvalidity). Blocking: run it in a thread."""
    addrs = sorted({a for v in cfg["kids"].values() for a in v})
    if not addrs:
        return [], cfg["last_uid"], cfg.get("uidvalidity", "")
    box = _connect(cfg)
    try:
        typ, _ = box.select(_quote(cfg.get("folder") or "INBOX"), readonly=True)   # read-only: never marks mail as read
        if typ != "OK":
            raise MailError(f"There's no folder called {cfg.get('folder')} in that mailbox.")
        validity = ""
        typ, data = box.response("UIDVALIDITY")
        if data and data[0]:
            validity = data[0].decode() if isinstance(data[0], bytes) else str(data[0])
        last = cfg["last_uid"] if validity == cfg.get("uidvalidity", "") else 0
        out, top = [], last
        for uid in _search(box, cfg, addrs, last)[-50:]:
            typ, data = box.uid("FETCH", uid, "(BODY.PEEK[])")
            raw = next((d[1] for d in data or [] if isinstance(d, tuple)), None)
            top = max(top, int(uid))
            if raw:
                m = parse(raw)
                m["uid"] = int(uid)
                out.append(m)
        return out, top, validity
    finally:
        try:
            box.logout()
        except Exception:
            pass


def test_login(cfg: dict) -> None:
    box = _connect(cfg)
    try:
        box.logout()
    except Exception:
        pass


# ---------------------------------------------------------------- storing and checking

_lock = asyncio.Lock()


def store(db: DB, cfg: dict, messages: list[dict]) -> int:
    n = 0
    for m in messages:
        kid = kid_for(m["to"], cfg["kids"])
        if not kid:
            continue
        if m["message_id"] and db.one("SELECT 1 FROM mail WHERE kid_id=? AND message_id=?", (kid, m["message_id"])):
            continue
        db.x("""INSERT INTO mail(kid_id,service,sender,subject,code,body,message_id,uid,at) VALUES(?,?,?,?,?,?,?,?,?)""",
             (kid, m["service"], m["sender"], m["subject"], m["code"], m["body"], m["message_id"], m.get("uid", 0), m["at"]))
        n += 1
    return n


async def check(db: DB, force: bool = False) -> dict:
    """Look for new mail now (or skip if someone looked in the last few seconds): the linked mailbox over IMAP,
    then each kid's own Gmail signed in with Google (gmailapi.py). Never raises: errors are saved for the
    dashboard to show."""
    from . import gmailapi
    cfg = load(db)
    if not force and time.time() - cfg.get("checked_at", 0) < FRESH_SECONDS:
        return cfg
    async with _lock:
        cfg = load(db)
        if not force and time.time() - cfg.get("checked_at", 0) < FRESH_SECONDS:
            return cfg
        if linked(cfg) and cfg["kids"]:
            try:
                msgs, top, validity = await asyncio.to_thread(fetch_new, cfg)
                store(db, cfg, msgs)
                cfg = load(db)        # a parent may have changed something meanwhile
                cfg.update(last_uid=top, uidvalidity=validity, error="")
            except MailError as e:
                cfg = load(db)
                cfg["error"] = str(e)
            except Exception as e:  # noqa: BLE001  (a mail server can answer anything; keep the hub up)
                log.warning("mail check failed: %r", e)
                cfg = load(db)
                cfg["error"] = f"Couldn't read the mailbox: {e}"
        try:
            await gmailapi.check(db)
        except Exception as e:  # noqa: BLE001
            log.warning("gmail check failed: %r", e)
        cfg["checked_at"] = time.time()
        save(db, cfg)
        return cfg


async def poll_forever(db: DB) -> None:
    while True:
        try:
            await check(db)
        except Exception as e:  # noqa: BLE001
            log.warning("mail poll: %r", e)
        await asyncio.sleep(POLL_SECONDS)


def recent(db: DB, kid_id: str | None = None, limit: int = 40, codes_only: bool = False, since: str | None = None) -> list[dict]:
    sql = "SELECT id,kid_id,service,sender,subject,code,at,seen FROM mail WHERE 1=1"
    args: list = []
    if kid_id:
        sql += " AND kid_id=?"
        args.append(kid_id)
    if codes_only:
        sql += " AND code!=''"
    if since:
        sql += " AND at>=?"
        args.append(since)
    sql += " ORDER BY at DESC, id DESC LIMIT ?"
    args.append(limit)
    return db.q(sql, tuple(args))


def fresh_codes(db: DB, now: datetime | None = None) -> list[dict]:
    now = now or datetime.now(timezone.utc)
    since = (now - timedelta(minutes=CODE_MINUTES)).astimezone(timezone.utc).isoformat(timespec="seconds")
    return [r for r in recent(db, codes_only=True, since=since, limit=10) if not r["seen"]]
