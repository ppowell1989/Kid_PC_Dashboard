"""Phone alerts: the hub tells the parents' iPhones (the Kids PC Parent app) when something needs them.

How it works
- The app registers its Apple push token with the hub, from inside the signed-in dashboard (so the token belongs to
  that parent). Each phone picks which kinds of alert it wants (CATS).
- A loop here reads what is new in the hub's own tables every few seconds (requests, PC events, held pictures, flagged
  searches, chat) and sends one alert per new thing to each phone that wants it. Nothing else in the hub has to call it,
  so a new place that writes a request or an event gets alerts for free.
- Alerts go straight from the hub to Apple's push service (api.push.apple.com), signed with the family's own APNs key
  (a .p8 file from their Apple developer account, pasted once in Settings). No other server sees them. The alert
  carries only a short line; tapping it opens the dashboard on the hub, which keeps everything else at home.
"""
from __future__ import annotations

import asyncio
import json
import logging
import re
import time

import httpx
import jwt
from fastapi import APIRouter, Depends, HTTPException
from pydantic import BaseModel, Field

from .config import Settings, get_settings
from .db import DB
from .security import current_parent

log = logging.getLogger("kidspc.push")
router = APIRouter()

KEY = "push_apns"          # kv: {"key_id", "team_id", "p8", "error"}
MARKS = "push_marks"       # kv: the newest row of each table already looked at
POLL_SECONDS = 3
REPEAT_SECONDS = 600       # the same PC problem for the same kid at most once in 10 minutes
HOSTS = {"production": "https://api.push.apple.com", "sandbox": "https://api.sandbox.push.apple.com"}

# What a phone can be told about, and whether a new phone gets it until a parent changes it.
CATS: dict[str, tuple[str, bool]] = {
    "requests": ("Requests: games, more time, websites, group chats, administrator", True),
    "pictures": ("Pictures or videos held for you to check", True),
    "flagged": ("Flagged words in chat or searches", True),
    "rules": ("Blocked games, browsers and Windows tools", True),
    "health": ("PC crashes and overheating", True),
    "installs": ("Installs that need you (sign-in, full disk, failed)", True),
    "security": ("Sign-ins from outside the house, and troubleshooting access", True),
    "installed": ("Games finished installing", False),
    "time": ("Time ran out", False),
    "chat": ("Every chat message", False),
    "web": ("Blocked websites", False),
}
EVENT_CATS = {
    "game_blocked": "rules", "browser_blocked": "rules", "tool_blocked": "rules", "lockdown_restored": "rules",
    "pc_crash": "health", "pc_hot": "health", "gpu_reset": "health", "driver_update_failed": "health",
    "game_install_failed": "installs", "game_install_no_space": "installs", "game_install_not_owned": "installs",
    "game_install_needs_signin": "installs", "app_install_failed": "installs", "launcher_missing": "installs",
    "launch_failed": "installs", "admin_failed": "installs", "family_view_blocked": "installs",
    "game_installed": "installed",
    "stopped_time_up": "time",
    "outside_signin": "security", "outside_signin_paused": "security",   # hub events (remote.py), no kid
    "fix_on": "security", "fix_key_made": "security", "fix_key_used": "security",   # troubleshooting access (fix.py)
}
# Tables read for new rows: (mark name, table). Each needs an INTEGER id that only grows.
TABLES = ("requests", "events", "chat", "searches", "chat_group_asks", "visits")


# --------------------------------------------------------------------------- what is new

def _kid_name(settings: Settings, kid_id: str | None) -> str:
    k = next((k for k in settings.kids if k.id == kid_id), None)
    return k.name if k else (kid_id or "")


def _marks(db: DB) -> dict:
    row = db.one("SELECT value FROM kv WHERE key=?", (MARKS,))
    return json.loads(row["value"]) if row else {}


def _save(db: DB, key: str, value: dict) -> None:
    db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", (key, json.dumps(value)))


def _top(db: DB, table: str) -> int:
    return (db.one(f"SELECT MAX(id) n FROM {table}") or {}).get("n") or 0


def _request_alert(db: DB, settings: Settings, r: dict) -> dict:
    k = _kid_name(settings, r["kid_id"])
    note = f" “{r['note'].strip()}”" if (r.get("note") or "").strip() else ""
    if r["kind"] == "time":
        title, body = f"{k} asks for {r['detail']} more minutes", note.strip() or "Tap Yes or No, or open Home."
    elif r["kind"] == "site":
        title, body = f"{r['asked_by'] or k} asks to {'open' if r['asked_by'] else 'visit'} {r['detail']}{f' on {k}{chr(39)}s PC' if r['asked_by'] else ''}", note.strip() or "Tap Yes or No, or open Home."
    else:
        pts = f" and offers {r['points']} points" if r.get("points") else ""
        title, body = f"{k} asks for {r['detail']}{pts}", note.strip() or "Open Home to say yes or no."
    if r["kind"] == "admin":
        from . import adminask
        a = adminask.details(db, r["id"])
        title = f"{k}'s PC asks to run {r['detail']} as administrator"
        body = (f"Made by {a['publisher']}" if a.get("publisher") else "Unknown maker") + (f", while playing {a['game']}" if a.get("game") else "") + (". Yes counts every time he plays." if a.get("own_game") else ". Tap Yes or No.")
    if r["kind"] == "gift":
        from . import gifts
        title, body = f"{k} got a Steam gift", f"Yes opens the Steam store on {k}'s PC for {gifts.OPEN_MINUTES} minutes so it can be accepted."
    # Yes and No right on the alert for time, websites and administrator requests; a game needs the catalogue pick on the dashboard.
    cat = {"time": "REQUEST", "site": "REQUEST", "admin": "REQUEST", "gift": "REQUEST"}.get(r["kind"], "OPEN")
    return {"cat": "requests", "kid": r["kid_id"], "title": title, "body": body, "link": "#home",
            "category": cat, "request_id": r["id"], "group": f"request-{r['kid_id']}"}


def _event_alert(settings: Settings, e: dict) -> dict | None:
    cat = EVENT_CATS.get(e["kind"])
    if not cat:
        return None
    if cat == "security":
        if e["kind"] == "outside_signin":
            title, body = "Signed in from outside the house", f"{e.get('detail')}. If that wasn't you, change your password."
        elif e["kind"] == "fix_on":
            title = f"Troubleshooting access is on for {_kid_name(settings, e['kid_id'])}'s PC"
            body = f"{e.get('detail')} turned it on. Turn it off on their page, under PC."
        elif e["kind"] == "fix_key_made":
            title, body = "A troubleshooting key was made", f"By {e.get('detail')}. If that wasn't you, delete it on a kid's page, under PC."
        elif e["kind"] == "fix_key_used":
            title, body = "The troubleshooting key is being used", f"From {e.get('detail')}. If nobody should be fixing anything, delete the key on a kid's page, under PC."
        else:
            title, body = "Outside sign-in paused for an hour", "Lots of wrong passwords from outside. Home Wi-Fi still works."
        return {"cat": cat, "kid": "", "title": title, "body": body, "link": f"#kid/{e['kid_id']}/pc" if e["kind"] == "fix_on" else "#settings/away", "category": "OPEN", "group": "security"}
    from .portal import EVENT_WORDS    # imported here: portal imports main, which imports this module
    k = _kid_name(settings, e["kid_id"])
    words = EVENT_WORDS.get(e["kind"], ("", "{k}: {d}"))[1]
    body = words.format(k=k, d=e.get("detail") or "").rstrip(": ")
    title = {"rules": f"{k}: blocked", "health": f"{k}'s PC needs a look", "installs": f"{k}'s PC: an install needs you",
             "installed": f"{k}: game installed", "time": f"{k}: time's up"}[cat]
    link = f"#kid/{e['kid_id']}/{'pc' if cat in ('health', 'installs') else 'activity'}"
    return {"cat": cat, "kid": e["kid_id"], "title": title, "body": body, "link": link, "category": "OPEN",
            "group": f"{e['kind']}-{e['kid_id']}", "repeat_key": (e["kind"], e["kid_id"]) if cat in ("health", "rules") else None}


def _chat_alerts(settings: Settings, m: dict) -> list[dict]:
    if m.get("removed_by"):
        return []
    out = []
    who = m.get("sender") or "Someone"
    pic = m.get("picture") or m.get("video")
    if m.get("held"):
        what = "video" if m.get("video") else "picture"
        out.append({"cat": "pictures", "kid": m.get("kid_id"), "title": f"A {what} from {who} is waiting for you",
                    "body": "The picture check held it. Open Home to look and let it through or remove it.",
                    "link": "#home", "category": "OPEN", "group": "held"})
    if m.get("flagged"):
        out.append({"cat": "flagged", "kid": m.get("kid_id"), "title": f"Flagged words in chat from {who}",
                    "body": (m.get("text") or "")[:120], "link": f"#messages/{m.get('conv') or ''}", "category": "OPEN", "group": "flagged"})
    # A parent's own messages never alert. Kids and friends do, for phones that asked for every message.
    if m.get("kid_id") or m.get("friend"):
        text = "" if m.get("held") else (m.get("text") or ("Sent a picture" if pic else ""))
        out.append({"cat": "chat", "kid": m.get("kid_id"), "title": who, "body": text[:160] or "New message",
                    "link": f"#messages/{m.get('conv') or ''}", "category": "OPEN", "group": f"chat-{m.get('conv')}"})
    return out


def scan(db: DB, settings: Settings) -> list[dict]:
    """Everything new since the last look, as alerts. The first look only takes the marks, so a hub that just got
    the feature (or a phone that just signed up) doesn't get a flood of old news."""
    marks = _marks(db)
    first = not marks
    out: list[dict] = []
    new_marks = dict(marks)
    for t in TABLES:
        top = _top(db, t)
        last = marks.get(t, top if first else 0)
        if top < last:                      # rows went away (history clean-up of a whole table); start again from here
            last = top
        new_marks[t] = top
        if top == last:
            continue
        rows = db.q(f"SELECT * FROM {t} WHERE id>? AND id<=? ORDER BY id LIMIT 200", (last, top))
        for r in rows:
            if t == "requests" and r.get("state") == "pending":
                out.append(_request_alert(db, settings, r))
            elif t == "events":
                a = _event_alert(settings, r)
                if a:
                    out.append(a)
            elif t == "chat":
                out.extend(_chat_alerts(settings, r))
            elif t == "searches" and r.get("flagged"):
                k = _kid_name(settings, r["kid_id"])
                out.append({"cat": "flagged", "kid": r["kid_id"], "title": f"{k} searched for something flagged",
                            "body": f"“{r['term'][:100]}”", "link": f"#kid/{r['kid_id']}/web", "category": "OPEN", "group": "flagged"})
            elif t == "chat_group_asks" and r.get("state") == "pending":
                k = _kid_name(settings, r["kid_id"])
                out.append({"cat": "requests", "kid": r["kid_id"], "title": f"{k} asks for a group chat",
                            "body": (r.get("name") or "").strip() or "Open Home to say yes or no.",
                            "link": "#home", "category": "OPEN", "group": f"request-{r['kid_id']}"})
            elif t == "visits" and r.get("blocked"):
                k = _kid_name(settings, r["kid_id"])
                out.append({"cat": "web", "kid": r["kid_id"], "title": f"{k}: website blocked", "body": r["domain"],
                            "link": f"#kid/{r['kid_id']}/web", "category": "OPEN", "group": f"web-{r['kid_id']}",
                            "repeat_key": ("web", r["kid_id"], r["domain"])})
    if new_marks != marks:
        _save(db, MARKS, new_marks)
    return out


def badge(db: DB) -> int:
    """The number on the app icon: things waiting for a parent."""
    n = db.one("SELECT COUNT(*) n FROM requests WHERE state='pending'")["n"]
    n += db.one("SELECT COUNT(*) n FROM chat WHERE held!='' AND removed_by=''")["n"]
    n += db.one("SELECT COUNT(*) n FROM chat_group_asks WHERE state='pending'")["n"]
    return n


# --------------------------------------------------------------------------- sending to Apple

def apns_config(db: DB) -> dict:
    row = db.one("SELECT value FROM kv WHERE key=?", (KEY,))
    return json.loads(row["value"]) if row else {}


_token_cache: dict[tuple, tuple[str, float]] = {}


def provider_token(cfg: dict) -> str:
    """Apple wants a fresh signed token at most once every 20 minutes and no older than an hour."""
    k = (cfg["key_id"], cfg["team_id"])
    tok, made = _token_cache.get(k, ("", 0.0))
    if tok and time.time() - made < 45 * 60:
        return tok
    tok = jwt.encode({"iss": cfg["team_id"], "iat": int(time.time())}, cfg["p8"], algorithm="ES256", headers={"kid": cfg["key_id"]})
    _token_cache[k] = (tok, time.time())
    return tok


def payload(alert: dict, n: int) -> dict:
    aps = {"alert": {"title": alert["title"], "body": alert["body"]}, "sound": "default", "badge": n,
           "thread-id": alert.get("group") or alert["cat"], "category": alert.get("category") or "OPEN"}
    p = {"aps": aps, "link": alert.get("link") or "", "cat": alert["cat"]}
    if alert.get("request_id"):
        p["request_id"] = alert["request_id"]
    return p


_client: httpx.AsyncClient | None = None


def _http() -> httpx.AsyncClient:
    global _client
    if _client is None:
        _client = httpx.AsyncClient(http2=True, timeout=15)
    return _client


async def send_one(db: DB, cfg: dict, dev: dict, body: dict, collapse: str = "") -> str:
    """Sends one alert to one phone. Returns "" when Apple took it, else Apple's reason."""
    headers = {"authorization": f"bearer {provider_token(cfg)}", "apns-topic": dev["bundle_id"],
               "apns-push-type": "alert", "apns-priority": "10"}
    if collapse:
        headers["apns-collapse-id"] = collapse[:64]
    url = f"{HOSTS.get(dev['env'], HOSTS['production'])}/3/device/{dev['token']}"
    try:
        r = await _http().post(url, headers=headers, content=json.dumps(body).encode())
    except httpx.HTTPError as e:
        return f"couldn't reach Apple: {type(e).__name__}"
    if r.status_code == 200:
        db.x("UPDATE push_devices SET last_ok=datetime('now'), last_error='' WHERE id=?", (dev["id"],))
        return ""
    try:
        reason = r.json().get("reason", "") or str(r.status_code)
    except ValueError:
        reason = str(r.status_code)
    if r.status_code == 410 or reason in ("BadDeviceToken", "Unregistered", "DeviceTokenNotForTopic"):
        # The app was deleted, or the token belongs to the other push environment. The app registers again on its next start.
        db.x("DELETE FROM push_devices WHERE id=?", (dev["id"],))
    elif reason in ("InvalidProviderToken", "ExpiredProviderToken", "MissingProviderToken"):
        _token_cache.clear()
        cfg = {**cfg, "error": "Apple refused the push key. Check the Key ID and Team ID, and that the key has Apple Push Notifications on."}
        _save(db, KEY, cfg)
    db.x("UPDATE push_devices SET last_error=? WHERE id=?", (reason[:200], dev["id"]))
    return reason


def devices(db: DB) -> list[dict]:
    out = db.q("SELECT * FROM push_devices ORDER BY created_at")
    for d in out:
        d["cats"] = json.loads(d["cats"] or "[]")
    return out


_recent: dict[tuple, float] = {}


async def deliver(db: DB, alerts: list[dict]) -> int:
    cfg = apns_config(db)
    if not alerts or not cfg.get("p8"):
        return 0
    devs = devices(db)
    if not devs:
        return 0
    n, sent, now = badge(db), 0, time.time()
    for a in alerts:
        rk = a.get("repeat_key")
        if rk:
            if now - _recent.get(rk, 0) < REPEAT_SECONDS:
                continue
            _recent[rk] = now
        for d in devs:
            if a["cat"] in d["cats"]:
                err = await send_one(db, cfg, d, payload(a, n), a.get("group", "") if rk else "")
                sent += not err
    if len(_recent) > 2000:
        _recent.clear()
    return sent


async def push_forever(db: DB, settings: Settings) -> None:
    while True:
        try:
            await deliver(db, scan(db, settings))
        except asyncio.CancelledError:
            raise
        except Exception:   # one bad row or a network hiccup must never stop alerts for good
            log.exception("phone alerts")
        await asyncio.sleep(POLL_SECONDS)


# --------------------------------------------------------------------------- dashboard and app endpoints

def _get_db() -> DB:
    from .main import get_db
    return get_db()


class KeyIn(BaseModel):
    p8: str = Field(min_length=50, max_length=4000)
    key_id: str = Field(pattern=r"^[A-Z0-9]{10}$")
    team_id: str = Field(pattern=r"^[A-Z0-9]{10}$")


class RegisterIn(BaseModel):
    token: str = Field(pattern=r"^[0-9a-fA-F]{32,200}$")
    env: str = Field(default="production", pattern=r"^(production|sandbox)$")
    bundle_id: str = Field(pattern=r"^[A-Za-z0-9.-]{3,155}$")
    name: str = Field(default="", max_length=60)


class DeviceIn(BaseModel):
    cats: list[str] | None = None
    name: str | None = Field(default=None, max_length=60)


@router.get("/api/parent/push")
def push_state(parent: str = Depends(current_parent), db: DB = Depends(_get_db)):
    cfg = apns_config(db)
    return {"configured": bool(cfg.get("p8")), "key_id": cfg.get("key_id", ""), "team_id": cfg.get("team_id", ""),
            "error": cfg.get("error", ""), "devices": devices(db),
            "cats": [{"key": k, "label": v[0], "default": v[1]} for k, v in CATS.items()]}


@router.put("/api/parent/push/key")
def push_key(body: KeyIn, parent: str = Depends(current_parent), db: DB = Depends(_get_db)):
    p8 = body.p8.strip()
    if "BEGIN PRIVATE KEY" not in p8:
        raise HTTPException(422, "That isn't a .p8 key. Open the AuthKey_….p8 file and paste all of it, BEGIN and END lines too.")
    cfg = {"key_id": body.key_id, "team_id": body.team_id, "p8": p8, "error": "", "by": parent}
    try:
        _token_cache.clear()
        provider_token(cfg)
    except Exception:
        raise HTTPException(422, "That key couldn't be read. Paste the whole AuthKey_….p8 file.")
    _token_cache.clear()
    _save(db, KEY, cfg)
    return {"ok": True}


@router.delete("/api/parent/push/key")
def push_key_off(parent: str = Depends(current_parent), db: DB = Depends(_get_db)):
    db.x("DELETE FROM kv WHERE key=?", (KEY,))
    _token_cache.clear()
    return {"ok": True}


@router.post("/api/parent/push/register")
def push_register(body: RegisterIn, parent: str = Depends(current_parent), db: DB = Depends(_get_db)):
    """The app calls this from inside the signed-in dashboard on every start, so a new token replaces the old one."""
    tok = body.token.lower()
    have = db.one("SELECT id FROM push_devices WHERE token=?", (tok,))
    name = re.sub(r"\s+", " ", body.name).strip() or "iPhone"
    if have:
        db.x("UPDATE push_devices SET parent=?, env=?, bundle_id=?, seen_at=datetime('now') WHERE id=?", (parent, body.env, body.bundle_id, have["id"]))
        did = have["id"]
    else:
        cats = [k for k, v in CATS.items() if v[1]]
        did = db.x("INSERT INTO push_devices(token,parent,name,env,bundle_id,cats) VALUES(?,?,?,?,?,?)",
                   (tok, parent, f"{parent}'s {name}" if parent.lower() not in name.lower() else name, body.env, body.bundle_id, json.dumps(cats)))
    return {"id": did, "configured": bool(apns_config(db).get("p8")), "badge": badge(db)}


@router.put("/api/parent/push/devices/{did}")
def push_device(did: int, body: DeviceIn, parent: str = Depends(current_parent), db: DB = Depends(_get_db)):
    if not db.one("SELECT id FROM push_devices WHERE id=?", (did,)):
        raise HTTPException(404)
    if body.cats is not None:
        db.x("UPDATE push_devices SET cats=? WHERE id=?", (json.dumps([c for c in body.cats if c in CATS]), did))
    if body.name is not None and body.name.strip():
        db.x("UPDATE push_devices SET name=? WHERE id=?", (body.name.strip(), did))
    return next(d for d in devices(db) if d["id"] == did)


@router.delete("/api/parent/push/devices/{did}")
def push_device_off(did: int, parent: str = Depends(current_parent), db: DB = Depends(_get_db)):
    db.x("DELETE FROM push_devices WHERE id=?", (did,))
    return {"ok": True}


@router.post("/api/parent/push/test")
async def push_test(parent: str = Depends(current_parent), db: DB = Depends(_get_db)):
    cfg = apns_config(db)
    if not cfg.get("p8"):
        raise HTTPException(409, "Add the push key first.")
    devs = devices(db)
    if not devs:
        raise HTTPException(409, "No phone has signed up yet. Open the GameBoundaries app on the phone and sign in.")
    a = {"cat": "test", "title": "GameBoundaries alerts work", "body": f"Sent by {parent} from the hub.", "link": "#home", "category": "OPEN"}
    out = []
    for d in devs:
        err = await send_one(db, cfg, d, payload(a, badge(db)))
        out.append({"id": d["id"], "name": d["name"], "ok": not err, "error": err})
    return {"results": out}
