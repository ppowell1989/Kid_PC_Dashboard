"""Steam gifts: a gift is accepted on a Steam store page (store.steampowered.com/gifts), which our store lock keeps shut.

Without this the kid gets Steam's gift window with nothing in it. The PC's helper sees Steam open that window
(SteamGifts.cs) and sends the event steam_gift, which becomes a request a parent answers from a phone. A yes opens the
store on his PCs for OPEN_MINUTES; the PC then restarts Steam once no game is running, because Steam shows waiting gifts
when it starts. The whole store loads meanwhile: Steam has no separate address for gifts.
"""
from __future__ import annotations

from .db import DB
from .lockdown import lockdown_for

OPEN_MINUTES = 30
QUIET_HOURS = 12        # after a no: Steam shows the same gift again at every start
DETAIL = "Steam gift"


def ask(db: DB, kid_id: str) -> None:
    lock = lockdown_for(db, kid_id)
    if lock["steam_store"] or lock["steam_store_until"]:
        return          # the page loads: nothing to ask
    if db.one("""SELECT 1 FROM requests WHERE kid_id=? AND kind='gift' AND (state='pending'
                 OR (state='declined' AND decided_at > datetime('now', ?)))""", (kid_id, f"-{QUIET_HOURS} hours")):
        return
    db.x("INSERT INTO requests(kid_id,kind,detail) VALUES(?,'gift',?)", (kid_id, DETAIL))
