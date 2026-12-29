"""How long the hub keeps history, and the clean-up that enforces it.

The windows live in the database (kv key "retention"), not config.yaml, so parents change them from the
dashboard and a hosted hub can keep one set per family later. 0 days means keep forever.
"""
from __future__ import annotations

import asyncio
import json
import logging
import shutil
from datetime import datetime, timedelta, timezone
from pathlib import Path

from .db import DB
from .fix import PICTURE_DAYS

log = logging.getLogger("hub.retention")

# kind -> (label for the dashboard, default days)
KINDS: dict[str, tuple[str, int]] = {
    "visits":   ("Web pages and sites", 30),
    "searches": ("Searches", 90),
    "activity": ("PC activity log", 30),
    "requests": ("Answered requests", 30),
    "invites":  ("Revoked voice links", 7),
    "chat":     ("Chat messages and pictures", 90),
    "mail":     ("Account emails and sign-in codes", 14),
}
CHOICES = (0, 1, 7, 14, 30, 90, 180, 365)
PRUNE_EVERY_SECONDS = 3600
PICTURES_DIR: Path | None = None   # chat pictures; main sets it at start
CHAT_LAST_ID = "chat_last_id"      # kv: the highest message number ever deleted (see _remember_chat_id)
KEEP_BACKUPS = 3                   # copies "Start fresh" makes before it deletes


def get(db: DB) -> dict[str, int]:
    row = db.one("SELECT value FROM kv WHERE key='retention'")
    saved = json.loads(row["value"]) if row else {}
    return {k: int(saved.get(k, default)) for k, (_, default) in KINDS.items()}


def put(db: DB, days: dict[str, int]) -> dict[str, int]:
    cur = get(db)
    cur.update({k: int(v) for k, v in days.items() if k in KINDS})
    db.x("INSERT INTO kv(key,value) VALUES('retention',?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", (json.dumps(cur),))
    return cur


def _cutoff(now: datetime, days: int) -> str:
    """The UTC day before which rows go. Timestamps in the DB come in a few shapes ("2026-11-24 03:00:00" from
    SQLite, ISO with an offset from the PCs and AdGuard), so compare by day: every shape starts with YYYY-MM-DD."""
    return (now.astimezone(timezone.utc) - timedelta(days=days)).strftime("%Y-%m-%d")


# kind -> [(sql deleting rows older than ?, optionally for one kid)]
_SQL = {
    "visits":   ["DELETE FROM visits WHERE at < ?{kid}"],
    "searches": ["DELETE FROM searches WHERE at < ?{kid}"],
    "activity": ["DELETE FROM events WHERE at < ?{kid}",
                 "DELETE FROM commands WHERE state != 'pending' AND created_at < ?{kid}",
                 "DELETE FROM fix_jobs WHERE state NOT IN ('pending','running') AND created_at < ?{kid}"],
    "requests": ["DELETE FROM requests WHERE state != 'pending' AND COALESCE(NULLIF(decided_at,''), created_at) < ?{kid}"],
    "invites":  ["DELETE FROM invites WHERE revoked=1 AND COALESCE(NULLIF(revoked_at,''), created_at) < ?{kid}"],
    "chat":     ["DELETE FROM chat WHERE at < ?"],   # all conversations; pictures go with their messages (below)
    "mail":     ["DELETE FROM mail WHERE at < ?{kid}"],
}


def clear(db: DB, kind: str, before: str = "9999", kid_id: str | None = None) -> int:
    """Delete one kind of history older than `before` (default: all of it), for one kid or everyone."""
    n = 0
    with db.tx() as c:
        if kind == "chat":
            _remember_chat_id(c)
        for sql in _SQL[kind]:
            if kid_id and "{kid}" in sql:
                cur = c.execute(sql.format(kid=" AND kid_id=?"), (before, kid_id))
            else:
                cur = c.execute(sql.format(kid=""), (before,))
            n += cur.rowcount
    if kind == "chat" and n:
        sweep_pictures(db)
    return n


def _remember_chat_id(c) -> None:
    """Message numbers must keep climbing after a clean-up. SQLite would start again at 1, and every open chat (the kids'
    PCs, the dashboard, a friend's page) only asks for messages after the last number it saw, so new ones would stay hidden."""
    c.execute("""INSERT INTO kv(key,value) SELECT ?, MAX(id) FROM chat WHERE id IS NOT NULL HAVING MAX(id) IS NOT NULL
                 ON CONFLICT(key) DO UPDATE SET value=MAX(CAST(value AS INTEGER), CAST(excluded.value AS INTEGER))""", (CHAT_LAST_ID,))


def backup(db: DB, folder: Path) -> Path:
    """A full copy of the database and the chat pictures, made before "Start fresh". The newest few are kept."""
    root = folder / "backups"
    to = root / f"start-fresh-{datetime.now(timezone.utc).strftime('%Y%m%d-%H%M%S-%f')}"
    to.mkdir(parents=True)
    db.x("VACUUM INTO ?", (str(to / "hub.db"),))
    if PICTURES_DIR and PICTURES_DIR.exists():
        shutil.copytree(PICTURES_DIR, to / "chat-pictures")
    for old in sorted(root.glob("start-fresh-*"))[:-KEEP_BACKUPS]:
        shutil.rmtree(old, ignore_errors=True)
    return to


def start_fresh(db: DB, today: str) -> dict[str, int]:
    """Empty the family's history so the kids start clean, after testing for example. Everything that is set up stays:
    kids, PCs, games and approvals, limits, live friend and family links and groups, linked accounts, purchases, emails,
    anything waiting for a parent, standing yeses for administrator programs, and today's play time and extra minutes
    (so nobody's time left jumps in the middle of the day)."""
    steps = [
        ("chats", "DELETE FROM chat", ()),
        ("groups", "DELETE FROM chat_groups WHERE ended=1", ()),
        ("groups", "DELETE FROM chat_group_asks WHERE state!='pending'", ()),
        ("web", "DELETE FROM visits", ()),
        ("web", "DELETE FROM searches", ()),
        ("activity", "DELETE FROM events", ()),
        ("activity", "DELETE FROM commands WHERE state!='pending'", ()),
        ("activity", "DELETE FROM fix_jobs WHERE state NOT IN ('pending','running')", ()),
        ("requests", """DELETE FROM requests WHERE state!='pending'
                        AND NOT (state='approved' AND id IN (SELECT request_id FROM admin_asks WHERE always=1))""", ()),
        ("links", "DELETE FROM invites WHERE revoked=1", ()),
        ("play", "DELETE FROM sessions", ()),
        ("play", "DELETE FROM game_play", ()),
        ("play", "DELETE FROM usage WHERE day!=?", (today,)),
        ("play", "DELETE FROM grants WHERE day!=?", (today,)),
    ]
    out: dict[str, int] = {}
    with db.tx() as c:
        _remember_chat_id(c)
        for what, sql, args in steps:
            out[what] = out.get(what, 0) + c.execute(sql, args).rowcount
        # What pointed at something that is gone now.
        c.execute("DELETE FROM admin_asks WHERE request_id NOT IN (SELECT id FROM requests)")
        for table in ("chat_members", "chat_names"):
            c.execute(f"DELETE FROM {table} WHERE conv LIKE 'group-%' AND conv NOT IN (SELECT id FROM chat_groups)")
    sweep_pictures(db)
    return out


def sweep_pictures(db: DB) -> int:
    """Delete photo and clip files no message points at any more."""
    if not PICTURES_DIR or not PICTURES_DIR.exists():
        return 0
    keep = {k for r in db.q("SELECT picture, video FROM chat WHERE picture!='' OR video!=''") for k in (r["picture"], r["video"]) if k}
    gone = 0
    for f in PICTURES_DIR.iterdir():
        if f.is_file() and f.name not in keep:
            f.unlink(missing_ok=True)
            gone += 1
    return gone


def prune(db: DB, now: datetime) -> dict[str, int]:
    db.x("UPDATE fix_jobs SET picture=NULL WHERE picture IS NOT NULL AND created_at < datetime(?, ?)",
         (now.astimezone(timezone.utc).strftime("%Y-%m-%d %H:%M:%S"), f"-{PICTURE_DAYS} days"))
    out = {}
    for kind, days in get(db).items():
        if days > 0:
            n = clear(db, kind, _cutoff(now, days))
            if n:
                out[kind] = n
    if out:
        log.info("pruned old history: %s", out)
    return out


async def prune_forever(db: DB, now) -> None:
    while True:
        try:
            prune(db, now())
        except Exception as exc:  # never let clean-up take the hub down
            log.warning("prune failed: %s", exc)
        await asyncio.sleep(PRUNE_EVERY_SECONDS)
