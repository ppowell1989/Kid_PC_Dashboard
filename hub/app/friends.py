"""Friends and relatives outside the house, and their links.

A friend is one person with one link, whichever kids at home they are friends with. The page behind the link shows every
one of those kids: a Call button and a chat for each. Underneath, `invites` keeps one row per kid and friend (that row is
what the chat with that kid hangs on), rows of the same person share `person`, and `friend_links` says which links open
whose page. Links made before this worked per kid, so one person can have more than one; all of them open the same page.
"""
from __future__ import annotations

import secrets

from fastapi import HTTPException

from .db import DB

GONE = "This invite link is no longer active."


def adopt(db: DB) -> None:
    """Once per invite: rows from before one-link-per-friend get a person and a link. Two kids' friends with the same name
    are the same person (a parent can take them apart by revoking one and inviting again under another name)."""
    for inv in db.q("SELECT code, kid_id, friend_name, kind, revoked FROM invites WHERE person='' ORDER BY created_at, rowid"):
        person = inv["code"]
        if inv["kind"] == "friend" and not inv["revoked"]:
            for p in db.q("""SELECT DISTINCT person FROM invites WHERE person!='' AND revoked=0 AND kind='friend'
                             AND lower(trim(friend_name))=lower(trim(?))""", (inv["friend_name"],)):
                if not db.one("SELECT 1 FROM invites WHERE person=? AND kid_id=? AND revoked=0", (p["person"], inv["kid_id"])):
                    person = p["person"]
                    break
        db.x("UPDATE invites SET person=? WHERE code=?", (person, inv["code"]))
        if not inv["revoked"]:
            db.x("INSERT OR IGNORE INTO friend_links(code,person) VALUES(?,?)", (inv["code"], person))


def of_link(db: DB, link: str) -> list[dict]:
    """The live invites of whoever owns this link, one per kid, oldest first. A 404 when the link is dead."""
    rows = db.q("""SELECT i.* FROM friend_links l JOIN invites i ON i.person=l.person
                   WHERE l.code=? AND i.revoked=0 ORDER BY i.created_at, i.rowid""", (link,))
    if not rows:
        raise HTTPException(404, GONE)
    return rows


def of_person(db: DB, person: str) -> list[dict]:
    return db.q("SELECT * FROM invites WHERE person=? AND revoked=0 ORDER BY created_at, rowid", (person,))


def link_of(db: DB, person: str) -> str:
    """The link to hand out: the person's first one. '' once they are revoked."""
    r = db.one("SELECT code FROM friend_links WHERE person=? ORDER BY rowid LIMIT 1", (person,))
    return r["code"] if r else ""


def identity(person: str) -> str:
    """Who they are in a voice room, so a parent's revoke can take them out of it."""
    return f"friend-{person[:8]}"


def add(db: DB, name: str, kid_ids: list[str], kind: str = "friend") -> str:
    """A new person with one new link. Returns the link's code."""
    person = secrets.token_urlsafe(18)
    db.x("INSERT INTO friend_links(code,person) VALUES(?,?)", (person, person))
    for i, kid_id in enumerate(kid_ids):
        # The first kid's row is named after the link itself.
        db.x("INSERT INTO invites(code,kid_id,friend_name,kind,person) VALUES(?,?,?,?,?)",
             (person if i == 0 else secrets.token_urlsafe(18), kid_id, name, kind, person))
    return person


def set_kids(db: DB, person: str, kid_ids: list[str]) -> list[str]:
    """Which kids this friend may talk to. Returns the kids who were taken away. A kid who comes back gets the same chat."""
    now = {i["kid_id"]: i for i in of_person(db, person)}
    name = next(iter(now.values()))["friend_name"]
    for kid_id in kid_ids:
        if kid_id in now:
            continue
        old = db.one("SELECT code FROM invites WHERE person=? AND kid_id=? AND revoked=1 ORDER BY rowid DESC LIMIT 1", (person, kid_id))
        if old:
            db.x("UPDATE invites SET revoked=0, revoked_at='' WHERE code=?", (old["code"],))
        else:
            db.x("INSERT INTO invites(code,kid_id,friend_name,person) VALUES(?,?,?,?)", (secrets.token_urlsafe(18), kid_id, name, person))
    gone = [k for k in now if k not in kid_ids]
    for kid_id in gone:
        db.x("UPDATE invites SET revoked=1, revoked_at=datetime('now') WHERE code=?", (now[kid_id]["code"],))
    return gone


def revoke(db: DB, person: str) -> None:
    """The whole person: every link, every kid, and alerts to their phone or browser."""
    db.x("UPDATE invites SET revoked=1, revoked_at=datetime('now') WHERE person=? AND revoked=0", (person,))
    db.x("DELETE FROM friend_links WHERE person=?", (person,))
    db.x("DELETE FROM friend_alerts WHERE person=?", (person,))
