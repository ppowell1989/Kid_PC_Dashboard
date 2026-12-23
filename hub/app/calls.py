"""Calls that ring: a kid calls a friend (or a brother), a friend calls a kid, and the other side is told.

The voice rooms themselves are LiveKit's. This keeps who is ringing whom. The kid's PC and the friend's page each ask for
news every couple of seconds; a friend whose page is closed gets an alert instead (webpush.py). Nobody answers in
RING_SECONDS: it becomes a missed call, written in their chat, so both sides (and the parents) see it later.
"""
from __future__ import annotations

import threading
import time
from pathlib import Path
from typing import Literal

from fastapi import APIRouter, Depends, HTTPException, Request
from fastapi.responses import FileResponse, JSONResponse
from pydantic import BaseModel, Field

from . import chat, friends, webpush
from .config import Kid, Settings, get_settings
from .db import DB
from .security import current_device

router = APIRouter()
STATIC = Path(__file__).parent / "static"

RING_SECONDS = 45
HERE_SECONDS = 8            # a PC or a friend's page that asked for news this recently is there
FOCUS_SECONDS = 5           # a page in front of the friend rings by itself; no alert on top of it
FAMILY_ROOM = "family-room"
MISSED = "Missed call"
KEEP_SECONDS = 2 * 24 * 3600

# Who asked for news when, and which room they are in. In memory: it is only about right now.
_here: dict[str, dict] = {}
_lock = threading.Lock()    # two taps at the same moment (both answer, both call) are taken one after the other


def reset_for_tests() -> None:
    _here.clear()


def get_db(request: Request) -> DB:
    return request.app.state.db


def _here_now(who: str, seconds: float = HERE_SECONDS) -> bool:
    return time.time() - _here.get(who, {}).get("at", 0) < seconds


def _room_of(who: str) -> str:
    return _here[who]["room"] if _here_now(who) else ""


def looking(person: str) -> bool:
    """The friend has the page in front of them, which shows and sounds everything itself."""
    return time.time() - _here.get(f"friend:{person}", {}).get("focus", 0) < FOCUS_SECONDS


def kid_room(kid_id: str) -> str:
    return f"room-{kid_id}"


# --------------------------------------------------------------------------- calls

def _sweep(db: DB, settings: Settings) -> None:
    now = time.time()
    for c in db.q("SELECT * FROM calls WHERE state='ringing' AND at < ?", (now - RING_SECONDS,)):
        _missed(db, settings, c)
    db.x("DELETE FROM calls WHERE at < ?", (now - KEEP_SECONDS,))


def _missed(db: DB, settings: Settings, c: dict) -> None:
    """Nobody answered, or the caller hung up first: the chat says so, and an alert that was ringing turns into "Missed call"."""
    db.x("UPDATE calls SET state='missed' WHERE id=?", (c["id"],))
    cs = chat.chat_settings(db)
    side, who = c["caller"].split(":", 1)
    if cs["friends" if c["conv"].startswith(chat.FRIEND) else "kids"]:
        chat.post(db, settings, c["conv"], c["caller_name"], who if side == "kid" else None, chat.FRIEND_MSG if side == "friend" else 0, MISSED, tell=False)
    if c["callee"].startswith("friend:"):
        webpush.alert(db, c["callee"].removeprefix("friend:"), settings.livekit.public_join_base, f"Missed call from {c['caller_name']}",
                      "Tap to call back or write a message.", tag="call")


def _new(db: DB, settings: Settings, caller: str, callee: str, caller_name: str, callee_name: str, room: str, conv: str, ring: bool = True) -> dict:
    """Ring the other side. When they are ringing this caller at the same moment, that is an answer."""
    with _lock:
        _sweep(db, settings)
        back = db.one("SELECT * FROM calls WHERE caller=? AND callee=? AND state='ringing'", (callee, caller))
        if back:
            db.x("UPDATE calls SET state='answered' WHERE id=?", (back["id"],))
            return {**back, "state": "answered"}
        same = db.one("SELECT * FROM calls WHERE caller=? AND callee=? AND state='ringing'", (caller, callee))
        if same:
            return same
        chat._limit(caller, "call")
        cid = db.x("INSERT INTO calls(caller,callee,caller_name,callee_name,room,conv,state,at) VALUES(?,?,?,?,?,?,?,?)",
                   (caller, callee, caller_name, callee_name, room, conv, "ringing" if ring else "answered", time.time()))
        return db.one("SELECT * FROM calls WHERE id=?", (cid,))


def _incoming(db: DB, me: str) -> dict | None:
    return db.one("SELECT * FROM calls WHERE callee=? AND state='ringing' ORDER BY id LIMIT 1", (me,))


def _act(db: DB, settings: Settings, me: str, cid: int, what: str) -> dict:
    with _lock:
        _sweep(db, settings)
        c = db.one("SELECT * FROM calls WHERE id=?", (cid,))
        if not c or me not in (c["caller"], c["callee"]):
            raise HTTPException(404, "That call isn't there any more.")
        if what == "cancel":
            if c["caller"] == me and c["state"] == "ringing":
                _missed(db, settings, c)
        elif c["callee"] != me:
            raise HTTPException(404, "That call isn't there any more.")
        elif c["state"] == "ringing":
            db.x("UPDATE calls SET state=? WHERE id=?", ("answered" if what == "answer" else "declined", cid))
        elif what == "answer" and c["state"] == "missed":
            raise HTTPException(404, f"{c['caller_name']} already hung up. Call back?")
        return db.one("SELECT * FROM calls WHERE id=?", (cid,))


def room_for(db: DB, kid: Kid, cid: int) -> str:
    """The room of a call this kid is in (his own room, the family's, or his brother's when their friend is already there)."""
    c = db.one("SELECT * FROM calls WHERE id=? AND state!='declined' AND at>?", (cid, time.time() - 12 * 3600))
    if not c or f"kid:{kid.id}" not in (c["caller"], c["callee"]):
        raise HTTPException(404, "That call isn't there any more.")
    return c["room"]


# --------------------------------------------------------------------------- can he talk right now?

def _kid_can(db: DB, settings: Settings, kid: Kid) -> bool:
    from .main import presence, today_state   # main imports this module
    if today_state(db, settings, kid).locked:
        return False
    return _here_now(f"kid:{kid.id}") or presence(db, settings, kid)["online"]


def _shared_room(db: DB, settings: Settings, kid: Kid, person: str) -> str:
    """The friend is already talking in another kid's room at home: that room, when everyone in it is this kid's friend too."""
    room = _room_of(f"friend:{person}")
    if not room or room == kid_room(kid.id) or not any(room == kid_room(k.id) for k in settings.kids):
        return ""
    mine = {i["person"] for i in db.q("SELECT person FROM invites WHERE kid_id=? AND revoked=0 AND kind='friend'", (kid.id,))}
    there = {w.removeprefix("friend:") for w in list(_here) if w.startswith("friend:") and _room_of(w) == room}
    return room if there <= mine else ""


# --------------------------------------------------------------------------- kid's PC (through the helper)

@router.get("/api/device/calls")
def device_calls(room: str = "", kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """The kid screen's news every two seconds: who is ringing him, how his own call is going, and which friends are around."""
    from .main import today_state
    me = f"kid:{kid.id}"
    _here[me] = {"at": time.time(), "room": room[:80]}
    _sweep(db, settings)
    c = None if today_state(db, settings, kid).locked else _incoming(db, me)
    out = db.q("SELECT id, state, callee_name FROM calls WHERE caller=? AND at>? ORDER BY id DESC LIMIT 5", (me, time.time() - 2 * RING_SECONDS))
    around = []
    for i in db.q("SELECT code, person, friend_name FROM invites WHERE kid_id=? AND revoked=0 AND kind='friend' ORDER BY friend_name", (kid.id,)):
        who = f"friend:{i['person']}"
        shared = _shared_room(db, settings, kid, i["person"])
        around.append({"id": chat.friend_conv(i["code"]), "name": i["friend_name"],
                       "state": "talking" if shared or _room_of(who) == kid_room(kid.id) else "here" if _here_now(who)
                       else "alerts" if webpush.has_alerts(db, i["person"]) else "away",
                       "with": next((k.name for k in settings.kids if kid_room(k.id) == shared), "") if shared else ""})
    return {"incoming": {"id": c["id"], "name": c["caller_name"], "family": c["room"] == FAMILY_ROOM} if c else None,
            "outgoing": [{"id": o["id"], "state": o["state"], "name": o["callee_name"]} for o in out], "friends": around}


class CallIn(BaseModel):
    to: str = Field(min_length=1, max_length=64)     # a friend's chat id, or kid:<id> for a brother


@router.post("/api/device/call", status_code=201)
def device_call(body: CallIn, kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    from .main import family_settings, today_state
    if today_state(db, settings, kid).locked:
        raise HTTPException(403, "Voice chat is off while the PC is locked.")
    me = f"kid:{kid.id}"
    if body.to.startswith("kid:"):
        bro = next((k for k in settings.kids if k.id == body.to[4:] and k.id != kid.id), None)
        if not bro:
            raise HTTPException(404, "You can't call that person.")
        if not family_settings(db)["voice"]:
            raise HTTPException(403, "Family voice is turned off. Ask Mom or Dad.")
        there = _room_of(f"kid:{bro.id}") == FAMILY_ROOM
        if not there and not _kid_can(db, settings, bro):
            raise HTTPException(403, f"{bro.name} can't talk right now.")
        c = _new(db, settings, me, f"kid:{bro.id}", kid.name, bro.name, FAMILY_ROOM, chat.KIDS, ring=not there)
    else:
        inv = next((i for i in db.q("SELECT * FROM invites WHERE kid_id=? AND revoked=0 AND kind='friend'", (kid.id,)) if chat.friend_conv(i["code"]) == body.to), None)
        if not inv:
            raise HTTPException(404, "You can't call that person.")
        who, room = f"friend:{inv['person']}", kid_room(kid.id)
        shared = _shared_room(db, settings, kid, inv["person"])
        there = bool(shared) or _room_of(who) == room
        c = _new(db, settings, me, who, kid.name, inv["friend_name"], shared or room, body.to, ring=not there)
        if c["state"] == "ringing" and not looking(inv["person"]):
            webpush.alert(db, inv["person"], settings.livekit.public_join_base, f"{kid.name} is calling", "Tap to answer.",
                          tag="call", hash=f"#call-{c['id']}", call=c["id"], ttl=RING_SECONDS)
    return {"id": c["id"], "state": c["state"], "name": c["callee_name"] if c["caller"] == me else c["caller_name"], "room": c["room"]}


@router.post("/api/device/call/{cid}/{what}")
def device_call_act(cid: int, what: Literal["answer", "decline", "cancel"], kid: Kid = Depends(current_device), db: DB = Depends(get_db),
                    settings: Settings = Depends(get_settings)):
    c = _act(db, settings, f"kid:{kid.id}", cid, what)
    return {"id": c["id"], "state": c["state"], "name": c["caller_name"], "room": c["room"]}


# --------------------------------------------------------------------------- friend's page

@router.get("/join/sw.js")
def worker():
    return FileResponse(STATIC / "friend-sw.js", media_type="text/javascript")


@router.get("/join/livekit.js")
def livekit_js():
    """The voice library, from the hub itself: a call never waits on (or fails with) somebody else's server."""
    return FileResponse(STATIC / "livekit-client.umd.js", media_type="text/javascript")


@router.get("/join/icon-{size}.png")
def icon(size: Literal["192", "512"]):
    return FileResponse(STATIC / f"friend-icon-{size}.png")


@router.get("/join/{code}/app.webmanifest")
def manifest(code: str, db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Lets the page be added to a phone's Home Screen, which iPhones need before they allow alerts."""
    kids = _kids_of(settings, friends.of_link(db, code))
    name = "Chat with " + " & ".join(k.name for k in kids) if kids else "Family chat"
    return JSONResponse({"name": name, "short_name": "Chat", "start_url": f"/join/{code}", "scope": "/join/", "display": "standalone",
                         "background_color": "#f4f7fc", "theme_color": "#f4f7fc",
                         "icons": [{"src": f"/join/icon-{s}.png", "sizes": f"{s}x{s}", "type": "image/png"} for s in (192, 512)]},
                        media_type="application/manifest+json")


def _kids_of(settings: Settings, mine: list[dict]) -> list[Kid]:
    return [k for i in mine for k in settings.kids if k.id == i["kid_id"]]


@router.get("/join/{code}/live")
def friend_live(code: str, focus: int = 0, room: str = "", db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """The friend page's news every two seconds: which kids can talk, who is calling, how their own call is going."""
    mine = friends.of_link(db, code)
    person, now = mine[0]["person"], time.time()
    me = f"friend:{person}"
    kids = _kids_of(settings, mine)
    _here[me] = {"at": now, "focus": now if focus else _here.get(me, {}).get("focus", 0),
                 "room": kid_room(room) if any(k.id == room for k in kids) else ""}
    _sweep(db, settings)
    c = _incoming(db, me)
    out = db.one("SELECT id, state, callee FROM calls WHERE caller=? AND at>? ORDER BY id DESC LIMIT 1", (me, now - 2 * RING_SECONDS))
    return {"name": mine[0]["friend_name"], "relative": mine[0]["kind"] == "relative",
            "kids": [{"id": k.id, "name": k.name, "can": _kid_can(db, settings, k), "talking": _room_of(f"kid:{k.id}") == kid_room(k.id),
                      "conv": chat.friend_conv(next(i["code"] for i in mine if i["kid_id"] == k.id))} for k in kids],
            "incoming": {"id": c["id"], "name": c["caller_name"], "kid": c["caller"].removeprefix("kid:")} if c else None,
            "outgoing": {"id": out["id"], "state": out["state"], "kid": out["callee"].removeprefix("kid:")} if out else None,
            "alert_key": webpush.public_key(db)}


class FriendCallIn(BaseModel):
    kid: str = Field(min_length=1, max_length=64)


@router.post("/join/{code}/call", status_code=201)
def friend_call(code: str, body: FriendCallIn, db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    mine = friends.of_link(db, code)
    inv = next((i for i in mine if i["kid_id"] == body.kid and i["kind"] == "friend"), None)
    kid = next((k for k in settings.kids if inv and k.id == inv["kid_id"]), None)
    if not kid:
        raise HTTPException(404, "You can't call that person.")
    there = _room_of(f"kid:{kid.id}") == kid_room(kid.id)
    can = _kid_can(db, settings, kid)
    c = _new(db, settings, f"friend:{inv['person']}", f"kid:{kid.id}", inv["friend_name"], kid.name, kid_room(kid.id),
             chat.friend_conv(inv["code"]), ring=not there)
    if c["state"] == "ringing" and not can:   # his PC is off or locked: say so now, and he finds the missed call later
        with _lock:
            _missed(db, settings, c)
        c["state"] = "off"
    return {"id": c["id"], "state": c["state"], "kid": kid.id, "name": kid.name}


@router.post("/join/{code}/call/{cid}/{what}")
def friend_call_act(code: str, cid: int, what: Literal["answer", "decline", "cancel"], db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    c = _act(db, settings, f"friend:{friends.of_link(db, code)[0]['person']}", cid, what)
    return {"id": c["id"], "state": c["state"], "name": c["caller_name"], "kid": c["room"].removeprefix("room-")}


class AlertKeys(BaseModel):
    p256dh: str = Field(min_length=80, max_length=100)
    auth: str = Field(min_length=20, max_length=30)


class AlertIn(BaseModel):
    endpoint: str = Field(min_length=20, max_length=1000)
    keys: AlertKeys


class AlertOff(BaseModel):
    endpoint: str = Field(max_length=1000)


@router.post("/join/{code}/alerts", status_code=201)
def friend_alerts_on(code: str, a: AlertIn, db: DB = Depends(get_db)):
    person = friends.of_link(db, code)[0]["person"]
    if not webpush.good_endpoint(a.endpoint):
        raise HTTPException(422, "Alerts don't work in this browser. Try Chrome, Edge, Firefox or Safari.")
    try:
        webpush.subscribe(db, person, code, a.endpoint, a.keys.p256dh, a.keys.auth)
    except ValueError:
        raise HTTPException(422, "The browser's alert key couldn't be read. Try again.")
    return {"on": True}


@router.post("/join/{code}/alerts/off")
def friend_alerts_off(code: str, a: AlertOff, db: DB = Depends(get_db)):
    webpush.unsubscribe(db, friends.of_link(db, code)[0]["person"], a.endpoint)
    return {"on": False}
