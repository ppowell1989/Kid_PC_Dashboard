"""Administrator requests: a program on a kid's PC wants administrator rights, and a parent says yes or no from a phone.

Windows would ask for a parent's password at the PC. Instead the PC's helper reads which program is asking, closes that
box and tells the hub (POST /api/device/admin-asks). It becomes a normal request (kind 'admin'), so the alert with Yes and
No, Home and the badge all work as for more time. On a yes the hub sends the PC one command (run_admin, the
request's number); the helper starts exactly the program it asked about, checking its fingerprint again first. The kid's
account stays a standard one and no password is typed or sent.

"Every time" remembers this program for this kid: same path, same file contents, same options. An update to the program
changes its contents, so it asks again. For the launcher of an approved game that needs these rights at every start
(own_game: Marvel Rivals), any yes counts every time: the parents already said yes to the game.
"""
from __future__ import annotations

import hashlib

from fastapi import APIRouter, Depends, HTTPException
from pydantic import BaseModel, Field

from .config import Kid
from .db import DB
from .security import current_device

router = APIRouter()


def _db() -> DB:
    from .main import get_db   # imported here: main imports this module
    return get_db()

WAIT_HOURS = 2          # nobody answered: the kid has moved on, and a late yes would start something out of the blue
QUIET_MINUTES = 15      # after a no, the same program is turned down without asking again
MAX_WAITING = 10


class AdminAsk(BaseModel):
    computer: str = Field(default="", max_length=64)
    program: str = Field(min_length=1, max_length=120)      # what the program calls itself, or its file name
    path: str = Field(min_length=4, max_length=400)
    args: str = Field(default="", max_length=4000)
    sha256: str = Field(pattern=r"^[0-9a-f]{64}$")
    publisher: str = Field(default="", max_length=120)      # from a signature Windows found valid; '' = none
    game: str = Field(default="", max_length=120)           # what he was playing
    own_game: bool = False                                  # the launcher of one of his games, which needs this at every start


def expire(db: DB) -> None:
    db.x("""UPDATE requests SET state='declined', decided_by='nobody in time', decided_at=datetime('now')
            WHERE kind='admin' AND state='pending' AND created_at < datetime('now', ?)""", (f"-{WAIT_HOURS} hours",))


@router.post("/api/device/admin-asks")
def device_admin_ask(a: AdminAsk, kid: Kid = Depends(current_device), db: DB = Depends(_db)):
    """What the helper does next: pending (wait for run_admin), approved (run it now) or declined."""
    expire(db)
    key = hashlib.sha256(f"{a.path.lower()}|{a.sha256}|{a.args}".encode()).hexdigest()
    same = db.one("""SELECT r.id, r.state, k.always, r.decided_by, r.decided_at > datetime('now', ?) AS recent
                     FROM admin_asks k JOIN requests r ON r.id=k.request_id
                     WHERE r.kid_id=? AND k.key=? ORDER BY (k.always AND r.state='approved') DESC, r.id DESC LIMIT 1""",
                  (f"-{QUIET_MINUTES} minutes", kid.id, key))
    if same:
        if same["state"] == "approved" and same["always"]:
            return {"id": same["id"], "state": "approved"}
        if same["state"] == "pending":
            return {"id": same["id"], "state": "pending"}
        if same["state"] == "declined" and same["recent"] and same["decided_by"] != "nobody in time":
            return {"id": same["id"], "state": "declined"}
    if db.one("SELECT COUNT(*) n FROM requests WHERE kid_id=? AND kind='admin' AND state='pending'", (kid.id,))["n"] >= MAX_WAITING:
        raise HTTPException(429, "too many administrator requests are waiting already")
    with db.tx() as c:
        rid = c.execute("INSERT INTO requests(kid_id,kind,detail) VALUES(?,'admin',?)", (kid.id, a.program)).lastrowid
        c.execute("INSERT INTO admin_asks(request_id,key,computer,path,args,publisher,game,own_game) VALUES(?,?,?,?,?,?,?,?)",
                  (rid, key, a.computer, a.path, a.args, a.publisher, a.game, int(a.own_game)))
    return {"id": rid, "state": "pending"}


def details(db: DB, rid: int) -> dict:
    return db.one("SELECT computer, path, args, publisher, game, own_game, always FROM admin_asks WHERE request_id=?", (rid,)) or {}


def approve(db: DB, kid_id: str, rid: int, always: bool, parent: str) -> None:
    db.x("UPDATE admin_asks SET always=MAX(?, own_game) WHERE request_id=?", (int(always), rid))
    db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,?,?,?)", (kid_id, "run_admin", str(rid), parent))
