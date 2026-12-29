"""Troubleshooting access: run a command on a kid's PC, or look at its screen, without sitting at it.

A parent switches it on per kid (the kid's page, PC, Troubleshooting access) with their own password, and it stays on until
a parent switches it off. While it is on, whoever is fixing something can queue jobs for that kid's PC:

- who "admin":  a PowerShell script as Windows' own SYSTEM account (services, installs, logs, anything).
- who "kid":    a PowerShell script in his signed-in account (his settings, his stores' files).
- who "screen": a picture of his screen.

The PC's helper asks for jobs every couple of seconds while the switch is on, runs one at a time and posts the output.
Every job needs a few words on why, and all of them are kept in the log on the dashboard and in Activity.

Who may queue jobs:
- a signed-in parent on the home network (never a dashboard session from outside), or
- the troubleshooting key: one long random key a parent makes on the dashboard, so the fixing also works when nobody is
  home. It works from outside too, but only on /api/fix/*: it can't switch access on, sign in, or read anything else.
  The hub keeps only its hash. Making a new one or deleting it ends the old one at once.
"""
from __future__ import annotations

import asyncio
import base64
import binascii
import hashlib
import hmac
import json
import secrets
from datetime import datetime, timedelta
from typing import Literal

from fastapi import APIRouter, Depends, HTTPException, Request, Response
from pydantic import BaseModel, Field

from . import remote, rules
from .config import Kid, Settings, get_settings
from .db import DB
from .security import SESSION_COOKIE, current_device, current_parent

router = APIRouter()

KEY = "fix_key"                 # kv: {"hash", "by", "at", "used_at"}
SCRIPT_MAX = 10_000             # characters: it travels on PowerShell's command line, which Windows caps at 32,767
OUTPUT_MAX = 300_000
PICTURE_MAX = 4_000_000
PICTURE_DAYS = 1                # pictures of his screen go after a day; the rest of the log follows the Activity setting
KEY_ALERT_HOURS = 12            # the key being used is told to the parents again after this long unused
COLS = "id,kid_id,who,script,why,timeout,computer,state,output,exit_code,by,created_at,started_at,done_at,picture IS NOT NULL AS has_picture"


def _db() -> DB:
    from .main import app
    return app.state.db


def _kid(settings: Settings, kid_id: str) -> Kid:
    from .main import kid_or_404   # main imports this module
    return kid_or_404(settings, kid_id)


def _now(settings: Settings) -> str:
    return rules.local_now(settings.timezone).isoformat(timespec="seconds")


def _kv(db: DB, key: str) -> dict | None:
    row = db.one("SELECT value FROM kv WHERE key=?", (key,))
    return json.loads(row["value"]) if row else None


def _put(db: DB, key: str, value: dict) -> None:
    db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", (key, json.dumps(value)))


def _event(db: DB, settings: Settings, kid_id: str, kind: str, detail: str) -> None:
    db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES(?,?,?,?)", (kid_id, kind, detail[:200], _now(settings)))


def access_for(db: DB, kid_id: str) -> dict:
    """Whether troubleshooting is on for his PC, and who switched it on when."""
    v = _kv(db, f"fix:{kid_id}")
    return {"on": True, "by": v["by"], "since": v["since"]} if v else {"on": False, "by": "", "since": ""}


# --------------------------------------------------------------------------- the switch and the key (parents only)

class SwitchIn(BaseModel):
    on: bool
    password: str = Field(default="", max_length=200)


@router.put("/api/parent/kids/{kid_id}/fix")
def switch(kid_id: str, body: SwitchIn, request: Request, parent: str = Depends(current_parent), db: DB = Depends(_db),
           settings: Settings = Depends(get_settings)):
    """On needs the parent's password again, so a phone or laptop left signed in isn't enough. Off never does."""
    kid = _kid(settings, kid_id)
    was = access_for(db, kid.id)["on"]
    if body.on:
        from .main import check_password
        check_password(parent, body.password, request, settings, db)
        if not was:
            _put(db, f"fix:{kid.id}", {"by": parent, "since": _now(settings)})
            _event(db, settings, kid.id, "fix_on", parent)
    else:
        db.x("DELETE FROM kv WHERE key=?", (f"fix:{kid.id}",))
        db.x("UPDATE fix_jobs SET state='cancelled', done_at=datetime('now') WHERE kid_id=? AND state='pending'", (kid.id,))
        if was:
            _event(db, settings, kid.id, "fix_off", parent)
    return access_for(db, kid.id)


@router.get("/api/parent/kids/{kid_id}/fix")
def log(kid_id: str, limit: int = 30, parent: str = Depends(current_parent), db: DB = Depends(_db), settings: Settings = Depends(get_settings)):
    kid = _kid(settings, kid_id)
    jobs = db.q(f"SELECT {COLS} FROM fix_jobs WHERE kid_id=? ORDER BY id DESC LIMIT ?", (kid.id, max(1, min(limit, 200))))
    return {**access_for(db, kid.id), "jobs": jobs}


def _key_state(db: DB) -> dict:
    k = _kv(db, KEY)
    return {"exists": bool(k), "by": k["by"] if k else "", "at": k["at"] if k else "", "used_at": k.get("used_at", "") if k else ""}


@router.get("/api/parent/fix-key")
def key_state(parent: str = Depends(current_parent), db: DB = Depends(_db)):
    return _key_state(db)


class KeyIn(BaseModel):
    password: str = Field(max_length=200)


@router.post("/api/parent/fix-key", status_code=201)
def key_make(body: KeyIn, request: Request, response: Response, parent: str = Depends(current_parent), db: DB = Depends(_db),
             settings: Settings = Depends(get_settings)):
    """A new key (the old one stops working). This answer is the only time it can be read."""
    if remote.came_from_outside(request, settings):
        raise HTTPException(403, "Make the key at home, on the home Wi-Fi.")
    from .main import check_password
    check_password(parent, body.password, request, settings, db)
    key = "kpcfix_" + secrets.token_urlsafe(32)
    _put(db, KEY, {"hash": hashlib.sha256(key.encode()).hexdigest(), "by": parent, "at": _now(settings), "used_at": ""})
    _event(db, settings, "", "fix_key_made", parent)
    response.headers["Cache-Control"] = "no-store"
    return {**_key_state(db), "key": key}


@router.delete("/api/parent/fix-key")
def key_delete(parent: str = Depends(current_parent), db: DB = Depends(_db)):
    db.x("DELETE FROM kv WHERE key=?", (KEY,))
    return _key_state(db)


# --------------------------------------------------------------------------- queueing jobs (a parent at home, or the key)

def fixer(request: Request, db: DB = Depends(_db), settings: Settings = Depends(get_settings)) -> str:
    """Who is asking: a parent's name, or "Claude" for the troubleshooting key."""
    tok = request.headers.get("authorization", "").removeprefix("Bearer ").strip()
    if tok:
        k = _kv(db, KEY)
        if not k or not hmac.compare_digest(hashlib.sha256(tok.encode()).hexdigest(), k["hash"]):
            raise HTTPException(401, "that troubleshooting key doesn't work")
        now = rules.local_now(settings.timezone)
        used = k.get("used_at") or ""
        if not used or now - datetime.fromisoformat(used) > timedelta(hours=KEY_ALERT_HOURS):
            from .main import client_ip
            _event(db, settings, "", "fix_key_used", client_ip(request))
        if not used or now - datetime.fromisoformat(used) > timedelta(minutes=1):
            _put(db, KEY, {**k, "used_at": now.isoformat(timespec="seconds")})
        return "Claude"
    if not request.cookies.get(SESSION_COOKIE):
        raise HTTPException(401, "needs the troubleshooting key")
    parent = current_parent(request, settings)
    if remote.came_from_outside(request, settings):
        raise HTTPException(403, "Commands can be sent from the dashboard only on the home Wi-Fi.")
    return parent


@router.get("/api/fix")
def status(who: str = Depends(fixer), db: DB = Depends(_db), settings: Settings = Depends(get_settings)):
    out = []
    for kid in settings.kids:
        s = db.one("SELECT seen_at, running FROM status WHERE kid_id=?", (kid.id,))
        online = bool(s) and rules.local_now(settings.timezone) - datetime.fromisoformat(s["seen_at"]) < timedelta(minutes=3)
        out.append({"id": kid.id, "name": kid.name, "on": access_for(db, kid.id)["on"], "online": online,
                    "seen_at": s["seen_at"] if s else "", "running": s["running"] if s else "",
                    "computers": [r["computer"] for r in db.q("SELECT computer FROM devices WHERE kid_id=? ORDER BY last_seen DESC", (kid.id,))]})
    return {"kids": out}


class JobIn(BaseModel):
    who: Literal["admin", "kid", "screen"]
    why: str = Field(min_length=3, max_length=200)      # shown to the parents in Activity
    script: str = Field(default="", max_length=SCRIPT_MAX)
    timeout: int = Field(default=60, ge=5, le=600)      # seconds
    computer: str = Field(default="", max_length=60)    # only needed when he has more than one PC


@router.post("/api/fix/{kid_id}/run", status_code=201)
def run(kid_id: str, body: JobIn, who: str = Depends(fixer), db: DB = Depends(_db), settings: Settings = Depends(get_settings)):
    kid = _kid(settings, kid_id)
    if not access_for(db, kid.id)["on"]:
        raise HTTPException(409, f"Troubleshooting access is off for {kid.name}'s PC. A parent switches it on on that kid's page, under PC.")
    if body.who != "screen" and not body.script.strip():
        raise HTTPException(422, "script is empty")
    if body.computer and not db.one("SELECT 1 FROM devices WHERE kid_id=? AND computer=?", (kid.id, body.computer)):
        raise HTTPException(422, f"{kid.name} has no computer called {body.computer}")
    jid = db.x("INSERT INTO fix_jobs(kid_id,who,script,why,timeout,computer,by) VALUES(?,?,?,?,?,?,?)",
               (kid.id, body.who, "" if body.who == "screen" else body.script, body.why.strip(), body.timeout, body.computer, who))
    return {"id": jid}


class SiteAsk(BaseModel):
    site: str = Field(min_length=3, max_length=200)     # "accounts.ea.com", or with a path to open just that part
    why: str = Field(min_length=3, max_length=200)      # shown to the parents with the request


@router.post("/api/fix/{kid_id}/site", status_code=201)
def ask_for_site(kid_id: str, body: SiteAsk, who: str = Depends(fixer), db: DB = Depends(_db), settings: Settings = Depends(get_settings)):
    """Asks the parents to allow a website the fixing needs. The key can only ask: a parent says yes or no."""
    from .main import allowed_sites, site_asked_for   # imported here: main imports this module
    kid = _kid(settings, kid_id)
    if not access_for(db, kid.id)["on"]:
        raise HTTPException(409, f"Troubleshooting access is off for {kid.name}'s PC. A parent switches it on on that kid's page, under PC.")
    site = site_asked_for(body.site, path=True).lower()
    if site in allowed_sites(db, settings):
        raise HTTPException(409, f"{site} is allowed already.")
    r = db.one("SELECT id FROM requests WHERE kid_id=? AND kind='site' AND detail=? AND state='pending'", (kid.id, site))
    return {"id": r["id"] if r else db.x("INSERT INTO requests(kid_id,kind,detail,note,asked_by) VALUES(?,'site',?,?,?)",
                                         (kid.id, site, body.why.strip(), who))}


@router.get("/api/fix/sites/{rid}")
def site_answer(rid: int, who: str = Depends(fixer), db: DB = Depends(_db)):
    r = db.one("SELECT id, kid_id, detail AS site, state, decided_by, reason FROM requests WHERE id=? AND kind='site'", (rid,))
    if not r:
        raise HTTPException(404, "no such request")
    return r


def _job(db: DB, jid: int) -> dict:
    j = db.one(f"SELECT {COLS} FROM fix_jobs WHERE id=?", (jid,))
    if not j:
        raise HTTPException(404, "no such job")
    return j


@router.get("/api/fix/jobs/{jid}")
async def job(jid: int, wait: int = 0, who: str = Depends(fixer), db: DB = Depends(_db)):
    """One job. wait: hold the answer up to this many seconds (50 at most) until it is finished."""
    for _ in range(max(0, min(wait, 50)) * 2):
        if _job(db, jid)["state"] not in ("pending", "running"):
            break
        await asyncio.sleep(0.5)
    return _job(db, jid)


def _picture(db: DB, jid: int) -> Response:
    row = db.one("SELECT picture FROM fix_jobs WHERE id=?", (jid,))
    if not row or not row["picture"]:
        raise HTTPException(404, "no picture")
    return Response(row["picture"], media_type="image/jpeg", headers={"Cache-Control": "no-store"})


@router.get("/api/fix/jobs/{jid}/picture")
def job_picture(jid: int, who: str = Depends(fixer), db: DB = Depends(_db)):
    return _picture(db, jid)


@router.get("/api/parent/fix/jobs/{jid}/picture")
def parent_picture(jid: int, parent: str = Depends(current_parent), db: DB = Depends(_db)):
    return _picture(db, jid)


# --------------------------------------------------------------------------- the PC's side

@router.get("/api/device/fix/next")
def device_next(computer: str = "", kid: Kid = Depends(current_device), db: DB = Depends(_db)):
    """The next job for this PC. It runs one at a time, so a job still "running" when it asks again was cut off."""
    db.x("""UPDATE fix_jobs SET state='failed', output='The PC restarted or lost the hub before this finished.', done_at=datetime('now')
            WHERE kid_id=? AND state='running' AND computer=?""", (kid.id, computer))
    if not access_for(db, kid.id)["on"]:
        return {"on": False, "job": None}
    j = db.one("SELECT id,who,script,timeout FROM fix_jobs WHERE kid_id=? AND state='pending' AND computer IN ('',?) ORDER BY id LIMIT 1",
               (kid.id, computer))
    if j:
        db.x("UPDATE fix_jobs SET state='running', computer=?, started_at=datetime('now') WHERE id=?", (computer, j["id"]))
    return {"on": True, "job": j}


class ResultIn(BaseModel):
    ok: bool
    exit_code: int | None = None
    output: str = Field(default="", max_length=OUTPUT_MAX)
    picture: str = Field(default="", max_length=PICTURE_MAX * 4 // 3 + 8)    # base64 JPEG


@router.post("/api/device/fix/{jid}")
def device_result(jid: int, body: ResultIn, kid: Kid = Depends(current_device), db: DB = Depends(_db)):
    if not db.one("SELECT 1 FROM fix_jobs WHERE id=? AND kid_id=?", (jid, kid.id)):
        raise HTTPException(404)
    pic = None
    if body.picture:
        try:
            pic = base64.b64decode(body.picture, validate=True)
        except (binascii.Error, ValueError):
            raise HTTPException(422, "picture is not base64")
        if not pic.startswith(b"\xff\xd8"):
            raise HTTPException(422, "picture is not a JPEG")
    db.x("UPDATE fix_jobs SET state=?, exit_code=?, output=?, picture=?, done_at=datetime('now') WHERE id=?",
         ("done" if body.ok else "failed", body.exit_code, body.output, pic, jid))
    return {}
