"""Text chat: the family chat, the kids' own chat, and one chat per approved friend.

Who can talk to whom
  family            Mom, Dad and every kid. Works while a PC is locked, so a kid can always reach a parent.
  kids              the brothers together, without the parents in it. Parents read it on the dashboard.
  friend-<hash>     one kid and one friend a parent invited (the same invite link as voice chat). The friend
                    writes from the invite page in any browser. Revoking the link ends the chat at once.
                    A parent can add more people to it, which makes it a group.
  group-<random>    a group a parent started: any mix of the kids, approved friends, family members from outside
                    the house (relatives, each with their own link) and the parents themselves. Parents who are in it
                    write in it; the others read it like every other chat. Ending it stops it for everyone.

Nobody gets into a chat unless a parent put them there: a friend or relative needs their own live link, and a
kid at home is only in the chats a parent made or approved.

Parents read every conversation, every picture and every link, and can remove a message (the kids and the
friend then see "A parent removed this message"; parents still see what it was). Pictures are re-saved by
the hub, which drops hidden data such as where a phone photo was taken. Words from the parents' flag list
are marked for them, the same as search terms.

A friend conversation's id is a hash of the invite code, not the code: the kid's shell never learns the
code, so a kid can't pass his friend's link on to someone else.
"""
from __future__ import annotations

import base64
import binascii
import hashlib
import io
import json
import re
import secrets
import time
from pathlib import Path

from fastapi import APIRouter, Depends, HTTPException, Request
from fastapi.concurrency import run_in_threadpool
from fastapi.responses import FileResponse, RedirectResponse
from pydantic import BaseModel, Field

from . import friends, media, rules, screening, webpush
from .config import Kid, Settings, get_settings
from .db import DB
from .security import current_device, current_parent

router = APIRouter()

FAMILY, KIDS, FRIEND, GROUP = "family", "kids", "friend-", "group-"
FRIEND_MSG, RELATIVE_MSG = 1, 2   # chat.friend: who wrote it from an invite page (0 = a kid or a parent)
DEFAULTS = {"kids": True, "friends": True, "pictures": True, "videos": True, "links": True}
MAX_TEXT = 500
MAX_PICTURE_BYTES = 15 * 1024 * 1024   # what a browser or the shell may send, before the hub shrinks it (an iPhone photo is 2-6 MB)
# Picture formats the hub takes in. Everything is re-saved as PNG or JPEG, so the kids' PCs and every browser can show it.
# MPO is how iPhones and many cameras save an ordinary JPEG; HEIF/HEIC is the iPhone's own photo format.
PICTURE_FORMATS = ("PNG", "JPEG", "MPO", "GIF", "WEBP", "BMP", "TIFF", "HEIF", "AVIF")
MAX_VIDEO_BYTES = 100 * 1024 * 1024    # a 30-second phone clip in 4K is about this; the hub keeps a much smaller copy
MAX_VIDEO_SECONDS = 30
VIDEO_SIDE = 1280                       # longest side of the copy the hub keeps (720p)
VIDEO_BRANDS = (b"qt  ", b"isom", b"iso2", b"mp41", b"mp42", b"avc1", b"M4V ", b"3gp4", b"3gp5", b"dash")
MAX_SIDE = 1600                        # longest side the hub keeps; plenty for a screenshot on a phone
REMOVED = "A parent removed this message."
HELD = "A picture is waiting for Mom or Dad to look at it."
LINK_RE = re.compile(r"(?i)\b(?:https?://|www\.)[^\s<>\"']+")
# Per sender, in memory: a friend's page is on the internet, so a stuck key or a script can't fill the hub.
RATE = {"text": (30, 60), "picture": (10, 600), "video": (5, 600), "call": (6, 300)}    # at most N in so many seconds
_sent: dict[tuple[str, str], list[float]] = {}


def get_db(request: Request) -> DB:
    return request.app.state.db


def store(request: Request) -> media.LocalStore:
    return request.app.state.media


def chat_settings(db: DB) -> dict:
    row = db.one("SELECT value FROM kv WHERE key='chat'")
    return {**DEFAULTS, **(json.loads(row["value"]) if row else {})}


def friend_conv(code: str) -> str:
    return FRIEND + hashlib.sha256(code.encode()).hexdigest()[:16]


def links_in(text: str) -> list[str]:
    return [u.rstrip(".,!?)") for u in LINK_RE.findall(text)]


def _locked(db: DB, settings: Settings, kid: Kid) -> bool:
    from .main import today_state   # main imports this module
    return today_state(db, settings, kid).locked


def _limit(who: str, kind: str) -> None:
    n, seconds = RATE[kind]
    now = time.time()
    recent = [t for t in _sent.get((who, kind), []) if now - t < seconds]
    if len(recent) >= n:
        raise HTTPException(429, "Slow down a little, then try again.")
    if len(_sent) > 5000:
        _sent.clear()
    _sent[(who, kind)] = recent + [now]


# --------------------------------------------------------------------------- conversations

def chat_name(db: DB, conv: str) -> str:
    r = db.one("SELECT name FROM chat_names WHERE conv=?", (conv,))
    return r["name"] if r else ""


def extra_members(db: DB, conv: str) -> list[dict]:
    """People a parent added to this chat (see add_member), or everyone in a group a parent started.
    Friends and relatives only while their own link is live."""
    return extra_members_of(db, db.q("SELECT kind, who, from_id FROM chat_members WHERE conv=? ORDER BY added_at, rowid", (conv,)))


def live_groups(db: DB) -> list[dict]:
    return db.q("SELECT id, created_at FROM chat_groups WHERE ended=0 ORDER BY created_at, rowid")


def _names(settings: Settings, members: list[dict], skip: list[tuple[str, str]] = ()) -> list[str]:
    kids = {k.id: k.name for k in settings.kids}
    return [m.get("name") or kids.get(m["who"], m["who"]) for m in members if (m["kind"], m["who"]) not in skip]


def _in(members: list[dict], kind: str, *who: str) -> bool:
    return any(m["kind"] == kind and m["who"] in who for m in members)


def _floor(db: DB, conv: str, kind: str, who: str) -> int:
    """An added member sees only what was said after they were added."""
    r = db.one("SELECT from_id FROM chat_members WHERE conv=? AND kind=? AND who=?", (conv, kind, who))
    return r["from_id"] if r else 0


def _floor_any(db: DB, conv: str, kind: str, codes: set[str]) -> int:
    """The same for a friend, who has one invite per kid: any of them may be the one a parent added."""
    return min((r["from_id"] for r in db.q("SELECT who, from_id FROM chat_members WHERE conv=? AND kind=?", (conv, kind)) if r["who"] in codes), default=0)


def _title(names: list[str]) -> str:
    return names[0] if len(names) == 1 else ", ".join(names[:-1]) + " & " + names[-1]


def kid_convs(db: DB, settings: Settings, kid: Kid) -> list[dict]:
    """The conversations one kid's shell shows, in order: family, the kids at home, each friend's chat (with anyone
    a parent added to it), then chats a parent added him to."""
    cs = chat_settings(db)
    kids = {k.id: k.name for k in settings.kids}
    out = [{"id": FAMILY, "title": "Family", "kind": "family"}]
    sibs = [k.name for k in settings.kids if k.id != kid.id]
    if cs["kids"] and sibs:
        out.append({"id": KIDS, "title": chat_name(db, KIDS) or " & ".join(sibs), "kind": "kids"})
    if cs["friends"]:
        for inv in db.q("SELECT code, kid_id, friend_name FROM invites WHERE revoked=0 AND kind='friend' ORDER BY created_at"):
            conv = friend_conv(inv["code"])
            extra = extra_members(db, conv)
            mine = inv["kid_id"] == kid.id
            if not mine and not any(m["kind"] == "kid" and m["who"] == kid.id for m in extra):
                continue
            people = ([] if mine else [kids.get(inv["kid_id"], inv["kid_id"])]) + [inv["friend_name"]] + \
                     [m.get("name") or kids.get(m["who"], m["who"]) for m in extra if not (m["kind"] == "kid" and m["who"] == kid.id)]
            out.append({"id": conv, "title": chat_name(db, conv) or _title(people), "kind": "group" if extra or not mine else "friend",
                        "people": people})
    for g in live_groups(db):
        members = extra_members(db, g["id"])
        if not _in(members, "kid", kid.id):
            continue
        people = _names(settings, members, [("kid", kid.id)])
        out.append({"id": g["id"], "title": chat_name(db, g["id"]) or _title(people or ["Just you"]), "kind": "group", "people": people})
    return out


def kid_conv(db: DB, settings: Settings, kid: Kid, conv: str) -> dict:
    c = next((c for c in kid_convs(db, settings, kid) if c["id"] == conv), None)
    if not c:
        raise HTTPException(404, "That chat isn't turned on.")
    if c["kind"] != "family" and _locked(db, settings, kid):
        raise HTTPException(403, "This chat is off while the PC is locked. Family chat still works.")
    return c


def friend_convs(db: DB, settings: Settings, code: str) -> list[dict]:
    """A friend's chats, whichever of their links they came with: their own with each kid they are friends with, plus any
    a parent added them to. A relative (family member outside the house) has only the groups a parent put them in."""
    kids = {k.id: k.name for k in settings.kids}
    mine = friends.of_link(db, code)
    kind, codes = mine[0]["kind"], {i["code"] for i in mine}
    me = [(kind, c) for c in codes]
    out = []
    for inv in db.q("SELECT code, kid_id, friend_name FROM invites WHERE revoked=0 AND kind='friend' ORDER BY created_at"):
        conv = friend_conv(inv["code"])
        extra = extra_members(db, conv)
        own = inv["code"] in codes
        if not own and not _in(extra, kind, *codes):
            continue
        people = [kids.get(inv["kid_id"], inv["kid_id"])] + ([] if own else [inv["friend_name"]]) + _names(settings, extra, me)
        out.append({"id": conv, "title": chat_name(db, conv) or _title(people), "own": own, "kid": inv["kid_id"] if own else "",
                    "floor": 0 if own else _floor_any(db, conv, kind, codes)})
    for g in live_groups(db):
        members = extra_members(db, g["id"])
        if not _in(members, kind, *codes):
            continue
        people = _names(settings, members, me)
        out.append({"id": g["id"], "title": chat_name(db, g["id"]) or _title(people or ["Just you"]), "own": False, "kid": "",
                    "floor": _floor_any(db, g["id"], kind, codes)})
    return sorted(out, key=lambda c: not c["own"])   # their own chats first


def _friend_conv_ok(db: DB, settings: Settings, code: str, conv: str) -> dict:
    convs = friend_convs(db, settings, code)
    if not conv:   # no pick yet: their own chat with the kid, or a relative's first group
        conv = next((c["id"] for c in convs if c["own"]), convs[0]["id"] if convs else "")
    c = next((c for c in convs if c["id"] == conv), None)
    if not c:
        raise HTTPException(404, "That chat isn't open to you.")
    return c


def _invite_for(db: DB, conv: str) -> dict | None:
    if not conv.startswith(FRIEND):
        return None
    return next((i for i in db.q("SELECT * FROM invites WHERE kind='friend'") if friend_conv(i["code"]) == conv), None)


def _group(db: DB, conv: str) -> dict | None:
    return db.one("SELECT * FROM chat_groups WHERE id=?", (conv,)) if conv.startswith(GROUP) else None


def live_friend(db: DB, code: str) -> dict:
    return friends.of_link(db, code)[0]


# --------------------------------------------------------------------------- messages

COLS = "id, conv, sender, kid_id, friend, text, at, picture, video, links, flagged, removed_by, held"


def _rows(db: DB, conv: str, after: int, limit: int = 100, floor: int = 0) -> list[dict]:
    rows = db.q(f"SELECT {COLS} FROM chat WHERE conv=? AND id>? ORDER BY id DESC LIMIT ?", (conv, max(after, floor), limit))
    return rows[::-1]


def _shown(m: dict, parent: bool) -> dict:
    """One message as a screen shows it. Kids and friends see a removed message as a short note; parents see it all."""
    out = {"id": m["id"], "conv": m["conv"], "sender": m["sender"], "kid_id": m["kid_id"], "friend": m["friend"] == FRIEND_MSG,
           "relative": m["friend"] == RELATIVE_MSG,
           "text": m["text"], "at": m["at"], "picture": bool(m["picture"]), "video": bool(m.get("video")), "links": json.loads(m["links"] or "[]"),
           "removed": bool(m["removed_by"])}
    if parent:
        out["flagged"] = bool(m["flagged"])
        out["removed_by"] = m["removed_by"]
        out["held"] = m.get("held") or ""
    elif m["removed_by"]:
        out.update(text=REMOVED, picture=False, video=False, links=[])
    elif m.get("held"):
        out.update(text=HELD, picture=False, video=False, links=[])
    return out


def post(db: DB, settings: Settings, conv: str, sender: str, kid_id: str | None, friend: int, text: str,
          picture: str = "", from_parent: bool = False, video: str = "", st: media.LocalStore | None = None, tell: bool = True) -> int:
    text = text.strip()
    if not text and not picture:
        raise HTTPException(422, "message is empty")
    links = links_in(text)
    if links and not from_parent and not chat_settings(db)["links"]:
        raise HTTPException(403, "Links are switched off in chat.")
    from .main import is_flagged
    now = rules.local_now(settings.timezone).isoformat(timespec="seconds")
    # The picture check (screening.py): a flagged picture or video is held until a parent lets it through.
    held = screening.check(st, picture, video) if st is not None and (picture or video) and not from_parent else ""
    # The number is one past every message there has ever been, deleted ones too (retention._remember_chat_id).
    mid = db.x("""INSERT INTO chat(id,conv,sender,kid_id,friend,text,at,picture,video,links,flagged,held)
                   VALUES(1 + MAX(COALESCE((SELECT MAX(id) FROM chat), 0),
                                  COALESCE((SELECT CAST(value AS INTEGER) FROM kv WHERE key='chat_last_id'), 0)),?,?,?,?,?,?,?,?,?,?,?)""",
                (conv, sender, kid_id, int(friend), text, now, picture, video, json.dumps(links), int(is_flagged(text, settings.flag_words)), held))
    if tell:
        _tell_outside(db, settings, conv, sender, friend, HELD if held else text or ("Sent a video" if video else "Sent a picture"))
    return mid


def _tell_outside(db: DB, settings: Settings, conv: str, sender: str, kind: int, words: str) -> None:
    """Friends and relatives in this chat who asked for alerts hear about a new message, unless they are looking at the page."""
    from . import calls
    if conv in (FAMILY, KIDS):
        return
    for r in db.q("SELECT person, MIN(link) link FROM friend_alerts GROUP BY person"):
        who = friends.of_person(db, r["person"])
        if not who or (who[0]["friend_name"] == sender and _msg_kind(who[0]) == kind) or calls.looking(r["person"]):
            continue
        if who[0]["kind"] == "friend" and not chat_settings(db)["friends"]:
            continue
        c = next((c for c in friend_convs(db, settings, r["link"]) if c["id"] == conv), None)
        if c:
            webpush.alert(db, r["person"], settings.livekit.public_join_base, sender if c["own"] else f"{sender} in {c['title']}", words,
                          tag=conv, hash=f"#chat-{conv}")


def _heif() -> None:
    """Teach Pillow to open iPhone HEIC photos (once). Without the package the hub still runs, minus HEIC."""
    global _heif_done
    if _heif_done:
        return
    _heif_done = True
    try:
        from pillow_heif import register_heif_opener
        register_heif_opener()
    except ImportError:
        pass


_heif_done = False


def save_picture(st: media.LocalStore, data: str) -> str:
    """Checks the picture really is one, shrinks it, and re-saves it without hidden data (camera, GPS)."""
    from PIL import Image, ImageOps
    _heif()
    try:
        raw = base64.b64decode(data.split(",", 1)[-1], validate=True)   # a browser's data: URL is fine too
    except (binascii.Error, ValueError):
        raise HTTPException(422, "That picture didn't come through. Try again.")
    if len(raw) > MAX_PICTURE_BYTES:
        raise HTTPException(413, "That picture is too big. Try a smaller one.")
    Image.MAX_IMAGE_PIXELS = 60_000_000
    try:
        im = Image.open(io.BytesIO(raw))
        fmt = im.format
        if fmt not in PICTURE_FORMATS:
            raise HTTPException(422, "That kind of picture can't be sent. Photos and screenshots work (JPEG, PNG, HEIC, GIF or WebP).")
        im.seek(0)                         # GIF, MPO, HEIC bursts: the first picture
        im = ImageOps.exif_transpose(im)   # keep a phone photo the right way up once its EXIF is gone
        im.thumbnail((MAX_SIDE, MAX_SIDE))
    except HTTPException:
        raise
    except Exception:
        if raw[4:8] == b"ftyp" and raw[8:12] in VIDEO_BRANDS:
            raise HTTPException(422, "That's a video. Use the video button, or send a photo or screenshot.")
        raise HTTPException(422, "That file isn't a picture the hub can open.")
    folder = st.ready()
    if fmt == "PNG":   # screenshots: keep them sharp
        name = st.new_key("png")
        if im.mode not in ("RGB", "RGBA", "L", "LA"):
            im = im.convert("RGBA")
        im.save(folder / name, "PNG", optimize=True)
    else:
        name = st.new_key("jpg")
        if im.mode in ("RGBA", "LA", "P"):
            im = im.convert("RGBA")
            bg = Image.new("RGB", im.size, "white")
            bg.paste(im, mask=im.split()[-1])
            im = bg
        elif im.mode != "RGB":
            im = im.convert("RGB")
        im.save(folder / name, "JPEG", quality=85)
    return name


def save_video(st: media.LocalStore, raw: bytes) -> tuple[str, str]:
    """Checks a clip, keeps a small copy (720p H.264 MP4, at most 30 s, no location or camera data) and a still
    picture from its start for the chat bubble. Returns (video key, picture key)."""
    import json as _json
    import shutil
    import subprocess
    if not raw:
        raise HTTPException(422, "That video didn't come through. Try again.")
    if len(raw) > MAX_VIDEO_BYTES:
        raise HTTPException(413, "That video is too big. Try a shorter one.")
    if not shutil.which("ffmpeg") or not shutil.which("ffprobe"):
        raise HTTPException(503, "Videos aren't set up on the home server yet.")
    src = st.scratch(".in")
    src.write_bytes(raw)
    out_key, pic_key = st.new_key("mp4"), st.new_key("jpg")
    out = st.ready() / out_key
    try:
        probe = subprocess.run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "format=duration:stream=codec_type",
                                "-of", "json", str(src)], capture_output=True, text=True, timeout=30)
        info = _json.loads(probe.stdout or "{}")
        if probe.returncode != 0 or not info.get("streams"):
            raise HTTPException(422, "That file isn't a video the hub can open.")
        seconds = float(info.get("format", {}).get("duration") or 0)
        if seconds > MAX_VIDEO_SECONDS + 0.5:
            raise HTTPException(422, f"Videos can be up to {MAX_VIDEO_SECONDS} seconds. This one is {round(seconds)} seconds.")
        side = f"scale='if(gt(iw,ih),min({VIDEO_SIDE},iw),-2)':'if(gt(iw,ih),-2,min({VIDEO_SIDE},ih))'"
        r = subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", str(src), "-t", str(MAX_VIDEO_SECONDS), "-map", "0:v:0", "-map", "0:a:0?",
                            "-map_metadata", "-1", "-map_chapters", "-1", "-vf", side, "-c:v", "libx264", "-preset", "veryfast", "-crf", "28",
                            "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "96k", "-ac", "2", "-movflags", "+faststart", str(out)],
                           capture_output=True, text=True, timeout=240)
        if r.returncode != 0 or not out.exists():
            out.unlink(missing_ok=True)
            raise HTTPException(422, "That video couldn't be converted. Try another one.")
        subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", str(out), "-frames:v", "1", "-q:v", "4", str(st.ready() / pic_key)],
                       capture_output=True, timeout=60)
        if not (st.ready() / pic_key).exists():
            pic_key = ""
    except subprocess.TimeoutExpired:
        out.unlink(missing_ok=True)
        raise HTTPException(422, "That video took too long to convert. Try a shorter one.")
    finally:
        src.unlink(missing_ok=True)
    return out_key, pic_key


async def read_upload(request: Request, limit: int) -> bytes:
    """The raw request body, refused as soon as it passes the limit."""
    buf = bytearray()
    async for chunk in request.stream():
        buf += chunk
        if len(buf) > limit:
            raise HTTPException(413, "That video is too big. Try a shorter one.")
    return bytes(buf)


def _media_link(request: Request, db: DB, mid: int, col: str, conv_ok) -> RedirectResponse:
    """Access is checked here; the file itself is reached through a short-lived signed link (see media.py)."""
    m = db.one(f"SELECT id, conv, {col} AS key, removed_by, held FROM chat WHERE id=?", (mid,))
    if not m or not m["key"] or not conv_ok(m) or not store(request).path(m["key"]).exists():
        raise HTTPException(404)
    return RedirectResponse(media.signed_link(get_settings().session_secret, m["key"]), status_code=307,
                            headers={"Cache-Control": "private, max-age=600"})


def _picture_file(request: Request, db: DB, mid: int, conv_ok) -> RedirectResponse:
    return _media_link(request, db, mid, "picture", conv_ok)


def _video_file(request: Request, db: DB, mid: int, conv_ok) -> RedirectResponse:
    return _media_link(request, db, mid, "video", conv_ok)


@router.get("/media/{key}")
def media_file(key: str, exp: int, sig: str, request: Request):
    """A photo or clip, for whoever holds a signed link. Reachable from outside the house, like /join."""
    if not media.KEY_RE.match(key) or not media.link_ok(get_settings().session_secret, key, exp, sig):
        raise HTTPException(404)
    path = store(request).path(key)
    if not path.exists():
        raise HTTPException(404)
    return FileResponse(path, media_type=media.TYPES[path.suffix], headers={"Cache-Control": "private, max-age=3600"})


class ChatIn(BaseModel):
    text: str = Field(min_length=1, max_length=MAX_TEXT)
    conv: str = Field(default=FAMILY, max_length=40)


class PictureIn(BaseModel):
    data: str = Field(min_length=8, max_length=21_000_000)    # base64 of at most MAX_PICTURE_BYTES, or a data: URL
    text: str = Field(default="", max_length=MAX_TEXT)
    conv: str = Field(default=FAMILY, max_length=40)


# --------------------------------------------------------------------------- kid's PC (through the helper)

@router.get("/api/device/chats")
def device_chats(kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """The kid's conversations, with the newest message id in each and the newest one not from him (for unread dots)."""
    locked = _locked(db, settings, kid)
    cs = chat_settings(db)
    out = []
    for c in kid_convs(db, settings, kid):
        last = db.one("SELECT MAX(id) n FROM chat WHERE conv=?", (c["id"],))["n"] or 0
        new = db.one("SELECT * FROM chat WHERE conv=? AND (kid_id IS NULL OR kid_id!=?) ORDER BY id DESC LIMIT 1", (c["id"], kid.id))
        other, words = (new["id"], _shown(new, False)) if new else (0, {})
        off = locked and c["kind"] != "family"
        out.append({**c, "last_id": last, "last_other_id": other, "can_send": not off,
                    # For the card that pops up over a game: who wrote and what (nothing while that chat is locked).
                    "last_from": words.get("sender", "") if not off else "",
                    "last_text": "" if off or not words else words["text"][:140] or ("Sent a video" if words["video"] else "Sent a picture"),
                    "note": "Off while the PC is locked" if off else ""})
    return {"convs": out, "pictures": cs["pictures"], "videos": cs["videos"], "links": cs["links"],
            "group_people": [{"ref": r, "name": p["name"], "kind": p["kind"]} for r, p in group_people(db, settings, kid).items()],
            "group_asks": [{"id": a["id"], "name": a["name"], "state": a["state"], "people": a["people"]} for a in kid_group_asks(db, settings, kid)]}


# --------------------------------------------------------------------------- a kid asking for a group

MAX_PENDING_ASKS = 3


def _ref_hash(code: str) -> str:
    return hashlib.sha256(("relative:" + code).encode()).hexdigest()[:16]


def group_people(db: DB, settings: Settings, kid: Kid) -> dict[str, dict]:
    """Who a kid may ask to have in a group: his brothers and sisters, Mom and Dad, his own approved friends, and
    family members with a link. Keyed by a reference the PC can hold: never an invite code, so a kid can't pass a
    link on."""
    out: dict[str, dict] = {}
    for k in settings.kids:
        if k.id != kid.id:
            out[f"kid:{k.id}"] = {"kind": "kid", "who": k.id, "name": k.name}
    for p in settings.parents:
        out[f"parent:{p.name}"] = {"kind": "parent", "who": p.name, "name": p.name}
    if chat_settings(db)["friends"]:
        for inv in db.q("SELECT code, friend_name FROM invites WHERE kid_id=? AND revoked=0 AND kind='friend' ORDER BY friend_name", (kid.id,)):
            out[f"friend:{friend_conv(inv['code'])}"] = {"kind": "friend", "who": inv["code"], "name": inv["friend_name"]}
    for inv in db.q("SELECT code, friend_name FROM invites WHERE revoked=0 AND kind='relative' ORDER BY friend_name"):
        out[f"relative:{_ref_hash(inv['code'])}"] = {"kind": "relative", "who": inv["code"], "name": inv["friend_name"]}
    return out


def extra_members_of(db: DB, members: list[dict]) -> list[dict]:
    """Names for a list of {kind, who}, leaving out friends and relatives whose link has since been revoked."""
    out = []
    for m in members:
        m = dict(m)
        if m["kind"] in ("friend", "relative"):
            inv = db.one("SELECT friend_name FROM invites WHERE code=? AND revoked=0 AND kind=?", (m["who"], m["kind"]))
            if not inv:
                continue
            m["name"] = inv["friend_name"]
        elif m["kind"] == "parent":
            m["name"] = m["who"]
        out.append(m)
    return out


def kid_group_asks(db: DB, settings: Settings, kid: Kid) -> list[dict]:
    """His asks still waiting, and the ones a parent answered in the last two days (so he sees the answer)."""
    rows = db.q("""SELECT * FROM chat_group_asks WHERE kid_id=? AND (state='pending' OR decided_at >= datetime('now','-2 days'))
                   ORDER BY id""", (kid.id,))
    for r in rows:
        r["people"] = _names(settings, extra_members_of(db, json.loads(r["members"])), [("kid", kid.id)])
    return rows


class GroupAskIn(BaseModel):
    name: str = Field(default="", max_length=40)
    people: list[str] = Field(min_length=1, max_length=20)   # refs from group_people
    note: str = Field(default="", max_length=200)


@router.post("/api/device/chat/group-ask", status_code=201)
def device_group_ask(a: GroupAskIn, kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """He picks people from his list; a parent sees the ask in Requests and starts the group (or says no)."""
    allowed = group_people(db, settings, kid)
    bad = [r for r in a.people if r not in allowed]
    if bad:
        raise HTTPException(422, "Someone in that list can't be added. Ask Mom or Dad to invite them first.")
    if db.one("SELECT COUNT(*) n FROM chat_group_asks WHERE kid_id=? AND state='pending'", (kid.id,))["n"] >= MAX_PENDING_ASKS:
        raise HTTPException(429, "You already asked for a few groups. Wait for Mom or Dad to answer those first.")
    members = [{"kind": "kid", "who": kid.id}] + [{"kind": allowed[r]["kind"], "who": allowed[r]["who"]} for r in dict.fromkeys(a.people)]
    aid = db.x("INSERT INTO chat_group_asks(kid_id,name,members,note) VALUES(?,?,?,?)", (kid.id, a.name.strip(), json.dumps(members), a.note.strip()))
    from .main import is_flagged
    return {"id": aid, "flagged": is_flagged(a.name + " " + a.note, settings.flag_words)}


@router.get("/api/device/chat")
def device_chat(after: int = 0, conv: str = FAMILY, kid: Kid = Depends(current_device), db: DB = Depends(get_db),
                settings: Settings = Depends(get_settings)):
    kid_conv(db, settings, kid, conv)
    return [{**_shown(m, False), "mine": m["kid_id"] == kid.id} for m in _rows(db, conv, after, floor=_floor(db, conv, "kid", kid.id))]


@router.post("/api/device/chat", status_code=201)
def device_chat_send(m: ChatIn, kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid_conv(db, settings, kid, m.conv)
    _limit(f"kid-{kid.id}", "text")
    return {"id": post(db, settings, m.conv, kid.name, kid.id, False, m.text)}


@router.post("/api/device/chat/picture", status_code=201)
def device_chat_picture(p: PictureIn, request: Request, kid: Kid = Depends(current_device), db: DB = Depends(get_db),
                        settings: Settings = Depends(get_settings)):
    kid_conv(db, settings, kid, p.conv)
    if not chat_settings(db)["pictures"]:
        raise HTTPException(403, "Pictures are switched off in chat.")
    _limit(f"kid-{kid.id}", "picture")
    name = save_picture(store(request), p.data)
    return {"id": post(db, settings, p.conv, kid.name, kid.id, False, p.text, picture=name, st=store(request))}


@router.get("/api/device/chat/picture/{mid}")
def device_chat_picture_file(mid: int, request: Request, kid: Kid = Depends(current_device), db: DB = Depends(get_db),
                             settings: Settings = Depends(get_settings)):
    mine = {c["id"] for c in kid_convs(db, settings, kid)}
    return _picture_file(request, db, mid, lambda m: m["conv"] in mine and m["id"] > _floor(db, m["conv"], "kid", kid.id) and not m["removed_by"] and not m["held"])


def _videos_ok(db: DB) -> None:
    if not chat_settings(db)["videos"]:
        raise HTTPException(403, "Videos are switched off in chat.")


@router.post("/api/device/chat/video", status_code=201)
async def device_chat_video(request: Request, conv: str = FAMILY, text: str = "", kid: Kid = Depends(current_device),
                            db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Body: the clip's bytes. Words with it go in ?text=."""
    kid_conv(db, settings, kid, conv)
    _videos_ok(db)
    _limit(f"kid-{kid.id}", "video")
    raw = await read_upload(request, MAX_VIDEO_BYTES)
    vid, pic = await run_in_threadpool(save_video, store(request), raw)
    return {"id": post(db, settings, conv, kid.name, kid.id, False, text[:MAX_TEXT], picture=pic, video=vid, st=store(request))}


@router.get("/api/device/chat/video/{mid}")
def device_chat_video_file(mid: int, request: Request, kid: Kid = Depends(current_device), db: DB = Depends(get_db),
                           settings: Settings = Depends(get_settings)):
    mine = {c["id"] for c in kid_convs(db, settings, kid)}
    return _video_file(request, db, mid, lambda m: m["conv"] in mine and m["id"] > _floor(db, m["conv"], "kid", kid.id) and not m["removed_by"] and not m["held"])


# --------------------------------------------------------------------------- friend's browser (invite link)

def _friend_ok(db: DB, inv: dict) -> None:
    """The parents' "friends" switch silences friends. Family members outside the house aren't friends: their
    groups keep working."""
    if not _is_relative(inv) and not chat_settings(db)["friends"]:
        raise HTTPException(403, "Text chat is switched off right now.")


def _is_relative(inv: dict) -> bool:
    return (inv.get("kind") or "friend") == "relative"


def _msg_kind(inv: dict) -> int:
    return RELATIVE_MSG if _is_relative(inv) else FRIEND_MSG


@router.get("/join/{code}/chat")
def friend_chat(code: str, after: int = 0, conv: str = "", db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    inv = live_friend(db, code)
    cs = chat_settings(db)
    relative = _is_relative(inv)
    kids = [k.name for i in friends.of_link(db, code) for k in settings.kids if k.id == i["kid_id"]]
    kid_name = _title(kids) if kids else ""
    if not relative and (not cs["friends"] or not kids):
        return {"on": False, "kid_name": kid_name, "friend_name": inv["friend_name"], "messages": [], "convs": []}
    convs = friend_convs(db, settings, code)
    base = {"on": True, "relative": relative, "kid_name": kid_name, "friend_name": inv["friend_name"],
            "pictures": cs["pictures"], "videos": cs["videos"], "links": cs["links"]}
    if not convs:   # a family member a parent hasn't put in a group yet
        return {**base, "messages": [], "conv": "", "title": "", "convs": []}
    c = _friend_conv_ok(db, settings, code, conv)
    me = _msg_kind(inv)
    msgs = [{**_shown(m, False), "mine": m["friend"] == me and m["sender"] == inv["friend_name"]}
            for m in _rows(db, c["id"], after, floor=c["floor"])]
    for m in msgs:
        m.pop("kid_id")
    for x in convs:
        x["last_id"] = db.one("SELECT MAX(id) n FROM chat WHERE conv=?", (x["id"],))["n"] or 0
        x["last_other_id"] = db.one("SELECT MAX(id) n FROM chat WHERE conv=? AND id>? AND NOT (friend=? AND sender=?)",
                                    (x["id"], x["floor"], me, inv["friend_name"]))["n"] or 0
        x.pop("floor")
    return {**base, "messages": msgs, "conv": c["id"], "title": c["title"], "convs": convs}


class FriendIn(BaseModel):
    text: str = Field(min_length=1, max_length=MAX_TEXT)
    conv: str = Field(default="", max_length=40)


@router.post("/join/{code}/chat", status_code=201)
def friend_chat_send(code: str, m: FriendIn, db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    inv = live_friend(db, code)
    _friend_ok(db, inv)
    c = _friend_conv_ok(db, settings, code, m.conv)
    _limit(f"friend-{code}", "text")
    return {"id": post(db, settings, c["id"], inv["friend_name"], None, _msg_kind(inv), m.text)}


@router.post("/join/{code}/chat/picture", status_code=201)
def friend_chat_picture(code: str, p: PictureIn, request: Request, db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    inv = live_friend(db, code)
    _friend_ok(db, inv)
    c = _friend_conv_ok(db, settings, code, "" if p.conv == FAMILY else p.conv)
    if not chat_settings(db)["pictures"]:
        raise HTTPException(403, "Pictures are switched off in chat.")
    _limit(f"friend-{code}", "picture")
    name = save_picture(store(request), p.data)
    return {"id": post(db, settings, c["id"], inv["friend_name"], None, _msg_kind(inv), p.text, picture=name, st=store(request))}


def _friend_media_ok(db: DB, settings: Settings, code: str):
    floors = {c["id"]: c["floor"] for c in friend_convs(db, settings, code)}
    return lambda m: m["conv"] in floors and m["id"] > floors[m["conv"]] and not m["removed_by"] and not m["held"]


@router.get("/join/{code}/chat/picture/{mid}")
def friend_chat_picture_file(code: str, mid: int, request: Request, db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    live_friend(db, code)
    return _picture_file(request, db, mid, _friend_media_ok(db, settings, code))


@router.post("/join/{code}/chat/video", status_code=201)
async def friend_chat_video(code: str, request: Request, text: str = "", conv: str = "", db: DB = Depends(get_db),
                            settings: Settings = Depends(get_settings)):
    inv = live_friend(db, code)
    _friend_ok(db, inv)
    _videos_ok(db)
    c = _friend_conv_ok(db, settings, code, conv)
    _limit(f"friend-{code}", "video")
    raw = await read_upload(request, MAX_VIDEO_BYTES)
    vid, pic = await run_in_threadpool(save_video, store(request), raw)
    return {"id": post(db, settings, c["id"], inv["friend_name"], None, _msg_kind(inv), text[:MAX_TEXT], picture=pic, video=vid, st=store(request))}


@router.get("/join/{code}/chat/video/{mid}")
def friend_chat_video_file(code: str, mid: int, request: Request, db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    live_friend(db, code)
    return _video_file(request, db, mid, _friend_media_ok(db, settings, code))


# --------------------------------------------------------------------------- parents' dashboard

@router.get("/api/parent/chat")
def parent_chat(after: int = 0, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    """The family chat, which the parents write in."""
    return [{**_shown(m, True), "mine": m["kid_id"] is None and not m["friend"] and m["sender"] == parent}
            for m in _rows(db, FAMILY, after)]


def parent_can_write(db: DB, conv: str, parent: str) -> bool:
    """Parents write in the family chat and in any group they are in. Every other chat is theirs to read."""
    if conv == FAMILY:
        return True
    try:
        _open_chat(db, conv)
    except HTTPException:
        return False
    return _in(extra_members(db, conv), "parent", parent)


def _parent_conv(db: DB, conv: str, parent: str) -> str:
    if not parent_can_write(db, conv, parent):
        raise HTTPException(403, "Parents write in the family chat and in groups they are in. The other chats are for reading.")
    return conv


@router.post("/api/parent/chat", status_code=201)
def parent_chat_send(m: ChatIn, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    return {"id": post(db, settings, _parent_conv(db, m.conv, parent), parent, None, False, m.text, from_parent=True)}


@router.post("/api/parent/chat/picture", status_code=201)
def parent_chat_picture(p: PictureIn, request: Request, parent: str = Depends(current_parent), db: DB = Depends(get_db),
                        settings: Settings = Depends(get_settings)):
    conv = _parent_conv(db, p.conv, parent)
    name = save_picture(store(request), p.data)
    return {"id": post(db, settings, conv, parent, None, False, p.text, picture=name, from_parent=True)}


def _stats(db: DB, conv: str) -> dict:
    s = db.one("""SELECT COUNT(*) n, MAX(at) last_at, SUM(picture!='') pictures, SUM(links!='[]' AND links!='') links,
                  SUM(flagged) flagged FROM chat WHERE conv=?""", (conv,))
    last = db.one("SELECT sender, text, picture FROM chat WHERE conv=? ORDER BY id DESC LIMIT 1", (conv,))
    return {"count": s["n"], "last_at": s["last_at"] or "", "pictures": s["pictures"] or 0, "links": s["links"] or 0,
            "flagged": s["flagged"] or 0, "last_id": db.one("SELECT MAX(id) n FROM chat WHERE conv=?", (conv,))["n"] or 0,
            "last": ({"sender": last["sender"], "text": last["text"] or ("Sent a picture" if last["picture"] else "")} if last else None)}


@router.get("/api/parent/chats")
def parent_chats(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Every conversation the kids have, for reading: the family chat, the brothers' chat, and each friend's
    (revoked friends too while their messages are kept)."""
    names = {k.id: k.name for k in settings.kids}
    out = [{"id": FAMILY, "title": "Family chat", "kind": "family", "who": "Everyone", "can_send": True, "active": True, "kid_ids": list(names)}]
    if len(settings.kids) > 1:
        out.append({"id": KIDS, "title": chat_name(db, KIDS) or " & ".join(names.values()), "kind": "kids", "who": "Just the kids",
                    "named": bool(chat_name(db, KIDS)), "kid_ids": list(names),
                    "can_send": False, "active": chat_settings(db)["kids"]})
    seen = set()
    for inv in db.q("SELECT code, kid_id, friend_name, revoked FROM invites WHERE kind='friend' ORDER BY created_at"):
        conv = friend_conv(inv["code"])
        seen.add(conv)
        extra = extra_members(db, conv)
        people = [names.get(inv["kid_id"], inv["kid_id"]), inv["friend_name"]] + _names(settings, extra)
        out.append({"id": conv, "title": chat_name(db, conv) or _title(people), "kind": "group" if extra else "friend",
                    "who": ("Group" if extra else "Friend") + (" (link revoked)" if inv["revoked"] else ""),
                    "can_send": not inv["revoked"] and _in(extra, "parent", parent),
                    "active": not inv["revoked"], "kid_id": inv["kid_id"], "people": people, "named": bool(chat_name(db, conv)),
                    "kid_ids": [inv["kid_id"]] + [m["who"] for m in extra if m["kind"] == "kid"],
                    "members": [{"kind": m["kind"], "who": m["who"], "name": m.get("name") or names.get(m["who"], m["who"])} for m in extra]})
    for g in db.q("SELECT * FROM chat_groups ORDER BY created_at, rowid"):
        members = extra_members(db, g["id"])
        people = _names(settings, members)
        out.append({"id": g["id"], "title": chat_name(db, g["id"]) or _title(people or ["Nobody"]), "kind": "group", "started": True,
                    "who": "Group" + (" (ended)" if g["ended"] else ""), "can_send": not g["ended"] and _in(members, "parent", parent),
                    "active": not g["ended"], "people": people, "named": bool(chat_name(db, g["id"])),
                    "kid_ids": [m["who"] for m in members if m["kind"] == "kid"],
                    "members": [{"kind": m["kind"], "who": m["who"], "name": m.get("name") or names.get(m["who"], m["who"])} for m in members]})
    # Messages from a friend whose revoked link has since been cleaned up are still the parents' to read.
    for r in db.q(f"SELECT DISTINCT conv FROM chat WHERE conv LIKE '{FRIEND}%'"):
        if r["conv"] not in seen:
            who = db.one("SELECT sender FROM chat WHERE conv=? AND friend=1 LIMIT 1", (r["conv"],))
            out.append({"id": r["conv"], "title": who["sender"] if who else "A friend", "kind": "friend",
                        "who": "Friend (link removed)", "can_send": False, "active": False})
    for c in out:
        c.update(_stats(db, c["id"]))
    return {"convs": out, "settings": chat_settings(db), "me": parent, "parents": [p.name for p in settings.parents]}


class Member(BaseModel):
    kind: str = Field(pattern="^(kid|friend|relative|parent)$")
    who: str = Field(min_length=1, max_length=64)     # kid id, the friend's or relative's invite code, or the parent's name


def _open_chat(db: DB, conv: str) -> dict:
    """A chat that can take more people: a live friend's chat, or a group that hasn't ended. The family and kids'
    chats already have everyone at home."""
    g = _group(db, conv)
    if g and not g["ended"]:
        return {"group": g, "base": []}
    inv = _invite_for(db, conv)
    if not inv or inv["revoked"]:
        raise HTTPException(404, "Only a live group or a live chat with a friend can take more people.")
    return {"group": None, "base": [("kid", inv["kid_id"]), ("friend", inv["code"])]}


def _check_member(db: DB, settings: Settings, m: Member) -> None:
    """Only people a parent already trusts: a kid at home, a parent, or someone with their own live link."""
    if m.kind == "kid":
        ok = any(k.id == m.who for k in settings.kids)
    elif m.kind == "parent":
        ok = any(p.name == m.who for p in settings.parents)
    else:
        ok = bool(db.one("SELECT 1 FROM invites WHERE code=? AND revoked=0 AND kind=?", (m.who, m.kind)))
    if not ok:
        raise HTTPException(422, {"kid": "That kid isn't on this hub.", "parent": "That parent isn't on this hub.",
                                  "friend": "Pick an approved friend. Invite them first if they don't have a link yet.",
                                  "relative": "Pick a family member who has a link. Add them under Family members first."}[m.kind])


@router.post("/api/parent/chats/{conv}/members", status_code=201)
def add_member(conv: str, m: Member, parent: str = Depends(current_parent), db: DB = Depends(get_db),
               settings: Settings = Depends(get_settings)):
    """Add someone to a group, or to a friend's chat (which makes it a group). They see what is said from now on,
    not what was said before."""
    c = _open_chat(db, conv)
    _check_member(db, settings, m)
    if (m.kind, m.who) in c["base"] or db.one("SELECT 1 FROM chat_members WHERE conv=? AND kind=? AND who=?", (conv, m.kind, m.who)):
        raise HTTPException(422, "They're already in this chat.")
    last = db.one("SELECT MAX(id) n FROM chat WHERE conv=?", (conv,))["n"] or 0
    db.x("INSERT OR IGNORE INTO chat_members(conv,kind,who,from_id,added_by) VALUES(?,?,?,?,?)", (conv, m.kind, m.who, last, parent))
    return {"ok": True}


@router.delete("/api/parent/chats/{conv}/members/{kind}/{who}")
def remove_member(conv: str, kind: str, who: str, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    db.x("DELETE FROM chat_members WHERE conv=? AND kind=? AND who=?", (conv, kind, who))
    return {"ok": True}


class GroupIn(BaseModel):
    name: str = Field(default="", max_length=40)
    members: list[Member] = Field(min_length=2, max_length=30)


@router.post("/api/parent/groups", status_code=201)
def start_group(g: GroupIn, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """A new group chat: at least one kid at home plus anyone else a parent trusts (the kids, approved friends,
    family members with a link, and the parents themselves)."""
    people = list({(m.kind, m.who): m for m in g.members}.values())
    for m in people:
        _check_member(db, settings, m)
    if not any(m.kind == "kid" for m in people):
        raise HTTPException(422, "A group needs at least one of the kids in it.")
    if len(people) < 2:
        raise HTTPException(422, "Pick at least two people.")
    gid = GROUP + secrets.token_hex(8)
    db.x("INSERT INTO chat_groups(id,created_by) VALUES(?,?)", (gid, parent))
    for m in people:
        db.x("INSERT INTO chat_members(conv,kind,who,from_id,added_by) VALUES(?,?,?,0,?)", (gid, m.kind, m.who, parent))
    if g.name.strip():
        db.x("INSERT INTO chat_names(conv,name) VALUES(?,?)", (gid, g.name.strip()))
    return {"id": gid}


@router.delete("/api/parent/groups/{gid}")
def end_group(gid: str, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    """Ends a group for everyone in it. Its messages stay for the parents to read until chat history is cleaned up."""
    if not _group(db, gid):
        raise HTTPException(404)
    db.x("UPDATE chat_groups SET ended=1, ended_at=datetime('now') WHERE id=? AND ended=0", (gid,))
    return {"ok": True}


@router.get("/api/parent/group-asks")
def parent_group_asks(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """The kids' asks for a group chat, waiting for a parent (shown in Requests)."""
    kids = {k.id: k.name for k in settings.kids}
    out = []
    for r in db.q("SELECT * FROM chat_group_asks WHERE state='pending' ORDER BY id"):
        members = extra_members_of(db, json.loads(r["members"]))
        out.append({"id": r["id"], "kid_id": r["kid_id"], "kid_name": kids.get(r["kid_id"], r["kid_id"]), "name": r["name"], "note": r["note"],
                    "created_at": r["created_at"], "people": _names(settings, members),
                    "members": [{"kind": m["kind"], "who": m["who"], "name": m.get("name") or kids.get(m["who"], m["who"])} for m in members]})
    return out


class AskAnswer(BaseModel):
    name: str | None = Field(default=None, max_length=40)   # a parent may rename it on the way
    members: list[Member] | None = None                        # or change who is in it


@router.post("/api/parent/group-asks/{aid}/approve")
def parent_group_ask_approve(aid: int, body: AskAnswer | None = None, parent: str = Depends(current_parent), db: DB = Depends(get_db),
                             settings: Settings = Depends(get_settings)):
    a = db.one("SELECT * FROM chat_group_asks WHERE id=? AND state='pending'", (aid,))
    if not a:
        raise HTTPException(404, "That ask was already answered.")
    body = body or AskAnswer()
    members = body.members if body.members is not None else [Member(**m) for m in extra_members_of(db, json.loads(a["members"]))
                                                             if m["kind"] in ("kid", "friend", "relative", "parent")]
    name = a["name"] if body.name is None else body.name
    gid = start_group(GroupIn(name=name, members=[Member(kind=m.kind, who=m.who) for m in members]), parent, db, settings)["id"]
    db.x("UPDATE chat_group_asks SET state='approved', decided_by=?, decided_at=datetime('now'), group_id=? WHERE id=?", (parent, gid, aid))
    return {"id": gid}


@router.post("/api/parent/group-asks/{aid}/decline")
def parent_group_ask_decline(aid: int, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    if not db.one("SELECT 1 FROM chat_group_asks WHERE id=? AND state='pending'", (aid,)):
        raise HTTPException(404, "That ask was already answered.")
    db.x("UPDATE chat_group_asks SET state='declined', decided_by=?, decided_at=datetime('now') WHERE id=?", (parent, aid))
    return {"ok": True}


# --------------------------------------------------------------------------- family members outside the house

class RelativeIn(BaseModel):
    name: str = Field(min_length=1, max_length=60)


def _join_link(settings: Settings, code: str) -> str:
    return f"{settings.livekit.public_join_base}/join/{code}"


@router.get("/api/parent/relatives")
def relatives(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Family members outside the house (grandparents, aunts and uncles, cousins), each with their own link.
    They chat only in groups a parent puts them in."""
    out = []
    for inv in db.q("SELECT code, friend_name, created_at FROM invites WHERE kind='relative' AND revoked=0 ORDER BY created_at"):
        groups = [chat_name(db, g["id"]) or _title(_names(settings, extra_members(db, g["id"])))
                  for g in live_groups(db) if _in(extra_members(db, g["id"]), "relative", inv["code"])]
        last = db.one("SELECT MAX(at) last FROM chat WHERE friend=? AND sender=?", (RELATIVE_MSG, inv["friend_name"]))
        out.append({"code": inv["code"], "name": inv["friend_name"], "link": _join_link(settings, inv["code"]),
                    "added": inv["created_at"], "groups": groups, "last_message": last["last"] or ""})
    return out


@router.post("/api/parent/relatives", status_code=201)
def add_relative(r: RelativeIn, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """A link for a family member. Revoke it like a friend's (DELETE /api/parent/invites/<code>)."""
    code = friends.add(db, r.name.strip(), [""], "relative")
    return {"code": code, "link": _join_link(settings, code)}


class ChatName(BaseModel):
    name: str = Field(default="", max_length=40)


@router.put("/api/parent/chats/{conv}/name")
def name_chat(conv: str, body: ChatName, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    """A name for a chat, shown to everyone in it. Empty goes back to the list of names."""
    if conv == FAMILY or (conv != KIDS and not _invite_for(db, conv) and not _group(db, conv)):
        raise HTTPException(404, "That chat can't be renamed.")
    if body.name.strip():
        db.x("INSERT INTO chat_names(conv,name) VALUES(?,?) ON CONFLICT(conv) DO UPDATE SET name=excluded.name", (conv, body.name.strip()))
    else:
        db.x("DELETE FROM chat_names WHERE conv=?", (conv,))
    return {"ok": True}


@router.get("/api/parent/chats/{conv}")
def parent_conv(conv: str, after: int = 0, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    return [{**_shown(m, True), "mine": m["kid_id"] is None and not m["friend"] and m["sender"] == parent}
            for m in _rows(db, conv, after, limit=300)]   # parents read every chat, whether they are in it or not


@router.get("/api/parent/chat-shared")
def parent_shared(days: int = 0, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Every picture and link sent in any chat, newest first."""
    from .main import since
    rows = db.q(f"SELECT {COLS} FROM chat WHERE (picture!='' OR (links!='[]' AND links!='')) AND at >= ? ORDER BY id DESC LIMIT 300",
                (since(settings, days),))
    return [_shown(m, True) for m in rows]


@router.get("/api/parent/chat/picture/{mid}")
def parent_chat_picture_file(mid: int, request: Request, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    return _picture_file(request, db, mid, lambda m: True)


@router.post("/api/parent/chat/video", status_code=201)
async def parent_chat_video(request: Request, text: str = "", conv: str = FAMILY, parent: str = Depends(current_parent),
                            db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    _parent_conv(db, conv, parent)
    raw = await read_upload(request, MAX_VIDEO_BYTES)
    vid, pic = await run_in_threadpool(save_video, store(request), raw)
    return {"id": post(db, settings, conv, parent, None, False, text[:MAX_TEXT], picture=pic, video=vid, from_parent=True)}


@router.get("/api/parent/chat/video/{mid}")
def parent_chat_video_file(mid: int, request: Request, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    return _video_file(request, db, mid, lambda m: True)


@router.delete("/api/parent/chat/{mid}")
def parent_remove(mid: int, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    """Hide a message from the kids and the friend. The parents keep seeing it, marked removed."""
    if not db.one("SELECT id FROM chat WHERE id=?", (mid,)):
        raise HTTPException(404)
    db.x("UPDATE chat SET removed_by=? WHERE id=? AND removed_by=''", (parent, mid))
    return {}


class ChatSettings(BaseModel):
    kids: bool | None = None       # the brothers' own chat
    friends: bool | None = None    # chat with invited friends
    pictures: bool | None = None   # photos and screenshots
    videos: bool | None = None     # clips up to 30 seconds
    links: bool | None = None      # web links in messages


@router.put("/api/parent/chat-settings")
def parent_chat_settings(c: ChatSettings, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    new = {**chat_settings(db), **{k: v for k, v in c.model_dump().items() if v is not None}}
    db.x("INSERT INTO kv(key,value) VALUES('chat',?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", (json.dumps(new),))
    return new


@router.get("/api/parent/chat-held")
def parent_chat_held(parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    """Pictures and videos the picture check held, waiting for a parent (shown in Requests)."""
    return {"check": screening.status(),
            "held": [_shown(m, True) for m in db.q(f"SELECT {COLS} FROM chat WHERE held!='' AND removed_by='' ORDER BY id DESC LIMIT 100")]}


@router.post("/api/parent/chat/{mid}/release")
def parent_chat_release(mid: int, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    """The picture check was wrong: let the kids (and the friend) see it."""
    if not db.one("SELECT 1 FROM chat WHERE id=? AND held!=''", (mid,)):
        raise HTTPException(404, "Nothing is held with that number.")
    db.x("UPDATE chat SET held='' WHERE id=?", (mid,))
    return {"ok": True}
