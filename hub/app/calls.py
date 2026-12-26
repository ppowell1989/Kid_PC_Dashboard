"""Calls that ring: a kid calls a friend (or a brother), a friend calls a kid, and the other side is told.

The voice rooms themselves are LiveKit's. This keeps who is ringing whom. The kid's PC and the friend's page each ask for
news every couple of seconds; a friend whose page is closed gets an alert instead (webpush.py). Nobody answers in
RING_SECONDS: it becomes a missed call, written in their chat, so both sides (and the parents) see it later.

One call that people are added to: whoever a kid calls comes into the call he is in, and whoever calls him lands there too,
so nobody has to leave one call to join another. A friend and a kid only ever share a call when that friend is on that
kid's list (`fits`). A parent can come into any call at home, from a link the dashboard makes for them.
"""
from __future__ import annotations

import secrets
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
from .security import current_device, current_parent, livekit_token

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
_passes: dict[str, dict] = {}   # a parent's way into a call: code -> who, which room, until when
_lock = threading.Lock()    # two taps at the same moment (both answer, both call) are taken one after the other


def reset_for_tests() -> None:
    _here.clear()
    _passes.clear()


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


# --------------------------------------------------------------------------- who is in a call, and who may come in

def _in(room: str) -> set[str]:
    return {w for w in list(_here) if room and _room_of(w) == room}


def room_of_kid(kid_id: str) -> str:
    return _room_of(f"kid:{kid_id}")


def _friends_kids(db: DB, person: str) -> set[str]:
    return {i["kid_id"] for i in db.q("SELECT kid_id FROM invites WHERE person=? AND revoked=0 AND kind='friend'", (person,))}


def misfit(db: DB, room: str, who: str) -> tuple[str, str] | None:
    """With `who` in this call too: a friend and a kid in it who aren't on each other's list, or None when all is well."""
    everyone = _in(room) | {who}
    kids = {w.removeprefix("kid:") for w in everyone if w.startswith("kid:")}
    for w in sorted(everyone):
        if w.startswith("friend:"):
            missing = kids - _friends_kids(db, w.removeprefix("friend:"))
            # Only a pair `who` is half of: two others who already share a call are not his doing.
            if missing and (w == who or who.removeprefix("kid:") in missing):
                return w.removeprefix("friend:"), who.removeprefix("kid:") if w != who else sorted(missing)[0]
    return None


def fits(db: DB, room: str, who: str) -> bool:
    return misfit(db, room, who) is None


def _misfit_words(db: DB, settings: Settings, pair: tuple[str, str]) -> str:
    friend = (db.one("SELECT friend_name FROM invites WHERE person=? AND revoked=0", (pair[0],)) or {"friend_name": "Your friend"})["friend_name"]
    kid = next((k.name for k in settings.kids if k.id == pair[1]), "your brother")
    return f"{friend} isn't on {kid}'s list, so they can't be in the same call. Ask Mom or Dad."


def people_with(db: DB, settings: Settings, kid: Kid) -> list[str]:
    """The names of everybody in the call with this kid: brothers first, then friends."""
    there = _in(room_of_kid(kid.id))
    names = [k.name for k in settings.kids if k.id != kid.id and f"kid:{k.id}" in there]
    for w in sorted(there):
        if w.startswith("friend:"):
            r = db.one("SELECT friend_name FROM invites WHERE person=? AND revoked=0", (w.removeprefix("friend:"),))
            names += [r["friend_name"]] if r else []
    return names


def rooms(settings: Settings) -> list[str]:
    """Every room a friend can be in: for taking someone out wherever they are."""
    return [FAMILY_ROOM] + [kid_room(k.id) for k in settings.kids]


def _between(db: DB, person: str, kid_id: str) -> dict | None:
    """The newest call between this friend and this kid that is ringing or was answered."""
    a, b = f"friend:{person}", f"kid:{kid_id}"
    return db.one("""SELECT * FROM calls WHERE ((caller=? AND callee=?) OR (caller=? AND callee=?)) AND state IN ('ringing','answered') AND at>?
                     ORDER BY id DESC LIMIT 1""", (a, b, b, a, time.time() - 12 * 3600))


def _must_wait(c: dict | None) -> bool:
    """The friend rang into a call that is already going on: they hear nothing of it until the kid answers."""
    return bool(c) and c["state"] == "ringing" and c["caller"].startswith("friend:") and _room_of(c["callee"]) == c["room"]


def friend_room(db: DB, settings: Settings, person: str, kid: Kid) -> str:
    """The room this friend may go into now to talk with this kid."""
    c = _between(db, person, kid.id)
    if _must_wait(c):
        raise HTTPException(409, f"Still ringing. {kid.name} hasn't answered yet.")
    room = c["room"] if c else kid_room(kid.id)
    if not fits(db, room, f"friend:{person}"):
        raise HTTPException(403, f"{kid.name} is in a call with somebody you don't know. Try again later.")
    return room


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


def check_kid_fits(db: DB, settings: Settings, kid: Kid, room: str) -> None:
    """Somebody may have come into that call since it started ringing."""
    if pair := misfit(db, room, f"kid:{kid.id}"):
        raise HTTPException(403, _misfit_words(db, settings, pair))


# --------------------------------------------------------------------------- can he talk right now?

def _kid_can(db: DB, settings: Settings, kid: Kid) -> bool:
    from .main import presence, today_state   # main imports this module
    if today_state(db, settings, kid).locked:
        return False
    return _here_now(f"kid:{kid.id}") or presence(db, settings, kid)["online"]


def _shared_room(db: DB, settings: Settings, kid: Kid, person: str) -> str:
    """The friend is already talking in another call at home: that room, when everyone in it is this kid's friend too."""
    room = _room_of(f"friend:{person}")
    if not room or room in (kid_room(kid.id), room_of_kid(kid.id)):
        return ""
    return room if fits(db, room, f"kid:{kid.id}") else ""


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
                       "state": "talking" if shared or _room_of(who) in (kid_room(kid.id), room[:80] or "-") else "here" if _here_now(who)
                       else "alerts" if webpush.has_alerts(db, i["person"]) else "away",
                       "with": next((k.name for k in settings.kids if k.id != kid.id and (room_of_kid(k.id) == shared or kid_room(k.id) == shared)), "") if shared else ""})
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
    now = _room_of(me)                    # the call he is in, and whether anybody else is in it
    talking = bool(_in(now) - {me})
    if body.to.startswith("kid:"):
        bro = next((k for k in settings.kids if k.id == body.to[4:] and k.id != kid.id), None)
        if not bro:
            raise HTTPException(404, "You can't call that person.")
        if not family_settings(db)["voice"]:
            raise HTTPException(403, "Family voice is turned off. Ask Mom or Dad.")
        his = room_of_kid(bro.id)
        room = now if talking else his or now or FAMILY_ROOM
        there = his == room
        if not there and not _kid_can(db, settings, bro):
            raise HTTPException(403, f"{bro.name} can't talk right now.")
        if pair := misfit(db, room, me if there else f"kid:{bro.id}"):
            raise HTTPException(403, _misfit_words(db, settings, pair))
        c = _new(db, settings, me, f"kid:{bro.id}", kid.name, bro.name, room, chat.KIDS, ring=not there)
    else:
        inv = next((i for i in db.q("SELECT * FROM invites WHERE kid_id=? AND revoked=0 AND kind='friend'", (kid.id,)) if chat.friend_conv(i["code"]) == body.to), None)
        if not inv:
            raise HTTPException(404, "You can't call that person.")
        who = f"friend:{inv['person']}"
        # Into the call he is in. If he isn't talking to anyone, into the one the friend is in; else his own room.
        room = now if talking else _shared_room(db, settings, kid, inv["person"]) or now or kid_room(kid.id)
        if pair := misfit(db, room, who):
            raise HTTPException(403, _misfit_words(db, settings, pair))
        c = _new(db, settings, me, who, kid.name, inv["friend_name"], room, body.to, ring=_room_of(who) != room)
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
    # The page says which kid it is in a call with; the hub knows which room that call is in.
    with_kid = next((k for k in kids if k.id == room), None)
    c = _between(db, person, with_kid.id) if with_kid else None
    _here[me] = {"at": now, "focus": now if focus else _here.get(me, {}).get("focus", 0),
                 "room": "" if not with_kid or _must_wait(c) else c["room"] if c else kid_room(with_kid.id)}
    _sweep(db, settings)
    c = _incoming(db, me)
    out = db.one("SELECT id, state, callee FROM calls WHERE caller=? AND at>? ORDER BY id DESC LIMIT 1", (me, now - 2 * RING_SECONDS))
    return {"name": mine[0]["friend_name"], "relative": mine[0]["kind"] == "relative",
            "kids": [{"id": k.id, "name": k.name, "can": _kid_can(db, settings, k), "talking": _open(db, person, k),
                      "conv": chat.friend_conv(next(i["code"] for i in mine if i["kid_id"] == k.id))} for k in kids],
            "incoming": {"id": c["id"], "name": c["caller_name"], "kid": c["caller"].removeprefix("kid:")} if c else None,
            "outgoing": {"id": out["id"], "state": out["state"], "kid": out["callee"].removeprefix("kid:")} if out else None,
            "alert_key": webpush.public_key(db)}


def _open(db: DB, person: str, kid: Kid) -> bool:
    """The friend can walk into this kid's call without ringing: it is his own room, or another friend is in it already."""
    room = room_of_kid(kid.id)
    return bool(room) and (room == kid_room(kid.id) or any(w.startswith("friend:") for w in _in(room))) and fits(db, room, f"friend:{person}")


class FriendCallIn(BaseModel):
    kid: str = Field(min_length=1, max_length=64)


@router.post("/join/{code}/call", status_code=201)
def friend_call(code: str, body: FriendCallIn, db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    mine = friends.of_link(db, code)
    inv = next((i for i in mine if i["kid_id"] == body.kid and i["kind"] == "friend"), None)
    kid = next((k for k in settings.kids if inv and k.id == inv["kid_id"]), None)
    if not kid:
        raise HTTPException(404, "You can't call that person.")
    me, now = f"friend:{inv['person']}", room_of_kid(kid.id)
    # Into the call he is in. In one with somebody this friend may not talk to, he can't be reached: it is a missed call.
    can = _kid_can(db, settings, kid) and fits(db, now, me)
    c = _new(db, settings, me, f"kid:{kid.id}", inv["friend_name"], kid.name, now if now and can else kid_room(kid.id),
             chat.friend_conv(inv["code"]), ring=not _open(db, inv["person"], kid))
    if c["state"] == "ringing" and not can:   # his PC is off or locked: say so now, and he finds the missed call later
        with _lock:
            _missed(db, settings, c)
        c["state"] = "off"
    # wait: he is talking with his brother, so the page stays out of that call until he answers.
    return {"id": c["id"], "state": c["state"], "kid": kid.id, "name": kid.name, "wait": _must_wait(c)}


@router.post("/join/{code}/call/{cid}/{what}")
def friend_call_act(code: str, cid: int, what: Literal["answer", "decline", "cancel"], db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    c = _act(db, settings, f"friend:{friends.of_link(db, code)[0]['person']}", cid, what)
    return {"id": c["id"], "state": c["state"], "name": c["caller_name"], "kid": next(w for w in (c["caller"], c["callee"]) if w.startswith("kid:")).removeprefix("kid:")}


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


# --------------------------------------------------------------------------- a parent comes in
#
# The dashboard at home is plain http, where browsers give no microphone, so the call opens on the outside address the
# friends' pages use. The link belongs to the signed-in parent who asked for it and works for a few minutes.

PASS_SECONDS = 10 * 60


def going_on(db: DB, settings: Settings) -> list[dict]:
    """The calls with a kid in them right now, one entry per call."""
    out: dict[str, dict] = {}
    for k in settings.kids:
        if room := room_of_kid(k.id):
            out.setdefault(room, {"kid": k.id, "names": [k.name] + people_with(db, settings, k)})
    return list(out.values())


class ParentIn(BaseModel):
    kid: str = Field(min_length=1, max_length=64)


@router.post("/api/parent/call", status_code=201)
def parent_call(body: ParentIn, parent: str = Depends(current_parent), settings: Settings = Depends(get_settings)):
    """A link into the call this kid is in."""
    room = room_of_kid(body.kid)
    if not room or not any(k.id == body.kid for k in settings.kids):
        raise HTTPException(404, "That call just ended.")
    now = time.time()
    for old in [c for c, p in list(_passes.items()) if p["until"] < now]:
        _passes.pop(old, None)
    code = secrets.token_urlsafe(24)
    _passes[code] = {"parent": parent, "room": room, "until": now + PASS_SECONDS}
    return {"link": f"{settings.livekit.public_join_base}/join/parent/{code}"}


@router.get("/join/parent/{code}")
def parent_page(code: str):
    return FileResponse(STATIC / "parent-call.html", media_type="text/html", headers={"Referrer-Policy": "no-referrer"})


@router.post("/join/parent/{code}/token")
def parent_token(code: str, settings: Settings = Depends(get_settings)):
    p = _passes.get(code)
    if not p or p["until"] < time.time():
        raise HTTPException(404, "This link has run out. Press Join the call on the dashboard again.")
    if not _in(p["room"]):
        raise HTTPException(404, "That call has ended.")
    who = p["parent"]
    return {"url": settings.livekit.url, "token": livekit_token(settings, f"parent-{who.lower()}", who, p["room"])}
