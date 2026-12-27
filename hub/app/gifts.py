"""Steam gifts: a gift is accepted on a Steam store page (store.steampowered.com/gifts), which our store lock keeps shut.

Without this the kid gets Steam's gift window with nothing in it. The PC's helper sees Steam open that window
(SteamGifts.cs) and sends the event steam_gift, which becomes a request a parent answers from a phone. A yes opens the
store on his PCs for OPEN_MINUTES; the PC then restarts Steam once no game is running, because Steam shows waiting gifts
when it starts. The whole store loads meanwhile: Steam has no separate address for gifts.

A game he accepted then installs by itself (`accepted`): the PC reads from Steam's own files which packages on his account
came as gifts and sends them here. Only a game from a gift is approved this way, once; one a parent takes away stays away.
The PC also sends which games Steam's Family View allows him, because a game that isn't on that list installs but won't start.
"""
from __future__ import annotations

import asyncio
import json
import time
from typing import Awaitable, Callable

from .db import DB
from .lockdown import lockdown_for

OPEN_MINUTES = 30
QUIET_HOURS = 12        # after a no: Steam shows the same gift again at every start
DETAIL = "Steam gift"
NEW_DAYS = 7            # a gift accepted longer ago than this was there before the hub looked, or Steam never told us about it


def ask(db: DB, kid_id: str) -> None:
    lock = lockdown_for(db, kid_id)
    if lock["steam_store"] or lock["steam_store_until"]:
        return          # the page loads: nothing to ask
    if db.one("""SELECT 1 FROM requests WHERE kid_id=? AND kind='gift' AND (state='pending'
                 OR (state='declined' AND decided_at > datetime('now', ?)))""", (kid_id, f"-{QUIET_HOURS} hours")):
        return
    db.x("INSERT INTO requests(kid_id,kind,detail) VALUES(?,'gift',?)", (kid_id, DETAIL))


# --------------------------------------------------------------------------- accepted gifts install by themselves

def _state(db: DB, kid_id: str) -> dict:
    """done: packages dealt with. games: app ids approved because they were gifts. told: those already alerted about."""
    row = db.one("SELECT value FROM kv WHERE key=?", (f"steam_gifts:{kid_id}",))
    return {"done": [], "games": [], "told": [], **(json.loads(row["value"]) if row else {})}


def _save(db: DB, key: str, value: object) -> None:
    db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", (key, json.dumps(value)))


def save_family_view(db: DB, kid_id: str, allowed: list[int] | None) -> None:
    """The app ids Family View lets this kid's Steam account play, or None when it doesn't hold games back."""
    _save(db, f"family_view:{kid_id}", None if allowed is None else [str(a) for a in allowed])


def family_view(db: DB, kid_id: str) -> set[str] | None:
    row = db.one("SELECT value FROM kv WHERE key=?", (f"family_view:{kid_id}",))
    allowed = json.loads(row["value"]) if row else None
    return None if allowed is None else set(allowed)


async def accepted(db: DB, kid_id: str, packages: list[dict], details: Callable[[str], Awaitable[dict]],
                   approve: Callable[[str, dict], Awaitable[None]], at: str) -> None:
    """Approve the games among newly accepted gifts. packages: {package, at (unix time), apps}; details: Steam's store page
    for an app id, {} when it can't be read; approve: adds the game and puts it on his PC's install list.

    A package Steam couldn't tell us about stays open and is looked at again with the PC's next report."""
    state = _state(db, kid_id)
    done = set(state["done"])
    for p in packages:
        if p["package"] in done:
            continue
        if p["at"] < time.time() - NEW_DAYS * 86400:
            done.add(p["package"])
            continue
        apps = [str(a) for a in p["apps"]]
        infos = await asyncio.gather(*(details(a) for a in apps))
        for app, info in zip(apps, infos):
            if info.get("type") != "game" or app in state["games"]:    # an add-on comes with its game
                continue
            state["games"].append(app)
            if db.one("""SELECT 1 FROM approvals a JOIN games g ON g.id=a.game_id
                         WHERE a.kid_id=? AND g.launcher='steam' AND g.launch_ref=?""", (kid_id, app)):
                continue
            if info.get("adult"):       # not one to put on a kid's PC unseen: a parent decides, as for any game he asks for
                db.x("INSERT INTO requests(kid_id,kind,detail,note,ref) VALUES(?,'game',?,'Came as a Steam gift',?)", (kid_id, info["name"], f"steam:{app}"))
                continue
            await approve(app, info)
            db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES(?,'gift_game',?,?)", (kid_id, info["name"], at))
        if apps and all(infos):
            done.add(p["package"])
    state["done"] = sorted(done)
    _tell_blocked(db, kid_id, state, at)
    _save(db, f"steam_gifts:{kid_id}", state)


def _tell_blocked(db: DB, kid_id: str, state: dict, at: str) -> None:
    """One alert for the gift games that install but won't start until an adult allows them in Steam."""
    allowed = family_view(db, kid_id)
    if allowed is None:
        return
    held = [a for a in state["games"] if a not in allowed and a not in state["told"]]
    titles = {r["launch_ref"]: r["title"] for r in db.q("""SELECT g.launch_ref, g.title FROM approvals a JOIN games g ON g.id=a.game_id
                                                          WHERE a.kid_id=? AND g.launcher='steam'""", (kid_id,))}
    held = [a for a in held if a in titles]
    if held:
        db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES(?,'family_view_blocked',?,?)", (kid_id, ", ".join(titles[a] for a in held), at))
        state["told"] += held
