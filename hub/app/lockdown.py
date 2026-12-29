"""Lockdown switches per kid: which programs may run on his PC, and which Steam pages load there.

- app_control (on by default): only programs in folders an administrator installed to may start in his Windows
  account (Program Files, Windows, the stores' game folders). Anything else is refused by Windows and closed by the
  helper, and shows in Activity as "tried to open ..." with an Allow button.
- allowed: programs or folders (full Windows paths) a parent let through anyway.
- steam_store (closed by default): when False, the Steam store doesn't load on his PC. The Steam library, installs and
  approved games keep working; buying stays with the parents.
- steam_store_until: the store is open until then, for accepting a Steam gift (gifts.py), and closes again by itself.
- steam_community (open by default, Patrick 2026-12-22): Steam adds friends on its community pages, so with these closed
  the kids can't become Steam friends. False closes them, and with them public profiles and forums.

Kept in the kv table as one JSON value per kid (lockdown:<kid>). The PC gets it in its rules as "lockdown".
"""
from __future__ import annotations

import json
import re
from datetime import datetime, timedelta, timezone

from fastapi import APIRouter, Depends, HTTPException
from pydantic import BaseModel, Field

from .config import Settings, get_settings
from .db import DB
from .security import current_parent

router = APIRouter()

DEFAULTS = {"app_control": True, "steam_store": False, "steam_community": True, "steam_store_until": None, "allowed": []}
MAX_ALLOWED = 100
# A full Windows path to a program or folder: C:\..., at least one folder deep, no "..".
_PATH = re.compile(r"^[A-Za-z]:\\(?:[^<>:\"/\\|?*\x00-\x1f]+\\?)+$")


def lockdown_for(db: DB, kid_id: str) -> dict:
    row = db.one("SELECT value FROM kv WHERE key=?", (f"lockdown:{kid_id}",))
    out = dict(DEFAULTS, allowed=[])
    if row:
        try:
            saved = json.loads(row["value"] or "{}")
            out["app_control"] = bool(saved.get("app_control", True))
            out["steam_store"] = bool(saved.get("steam_store", False))
            out["steam_community"] = bool(saved.get("steam_community", True))
            out["allowed"] = [p for p in saved.get("allowed", []) if isinstance(p, str)][:MAX_ALLOWED]
            until = datetime.fromisoformat(saved["steam_store_until"]) if saved.get("steam_store_until") else None
            if until and until > datetime.now(timezone.utc):
                out["steam_store_until"] = until.isoformat()
        except (ValueError, AttributeError, TypeError):
            pass
    return out


def open_store_for(db: DB, kid_id: str, minutes: int) -> None:
    """Open the Steam store on this kid's PCs for a while. Nothing has to run to close it: the time just passes."""
    until = datetime.now(timezone.utc) + timedelta(minutes=minutes)
    _save(db, kid_id, {**lockdown_for(db, kid_id), "steam_store_until": until.isoformat(timespec="seconds")})


def _save(db: DB, kid_id: str, value: dict) -> dict:
    db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
         (f"lockdown:{kid_id}", json.dumps(value)))
    return value


def clean_path(path: str) -> str:
    p = path.strip().replace("/", "\\")
    if len(p) > 260 or ".." in p or not _PATH.match(p):
        raise HTTPException(422, "That isn't a full Windows path to a program or folder, like C:\\Games\\MyGame\\Game.exe")
    return p.rstrip("\\") if len(p) > 3 else p


def program_name(path: str) -> str:
    """'C:\\Users\\adam\\Downloads\\Cool Game.exe' -> 'Cool Game'."""
    leaf = path.replace("/", "\\").rstrip("\\").rsplit("\\", 1)[-1]
    return re.sub(r"\.(exe|com|bat|cmd|msi|scr)$", "", leaf, flags=re.I) or path


def is_allowed(lock: dict, path: str) -> bool:
    p = path.lower()
    return any(p == a.lower() or p.startswith(a.lower().rstrip("\\") + "\\") for a in lock["allowed"])


def _kid(settings: Settings, kid_id: str):
    from .main import kid_or_404   # main imports this module
    return kid_or_404(settings, kid_id)


def _db() -> DB:
    from .main import app
    return app.state.db


class LockdownIn(BaseModel):
    app_control: bool | None = None
    steam_store: bool | None = None
    steam_community: bool | None = None


@router.get("/api/parent/kids/{kid_id}/lockdown")
def get_lockdown(kid_id: str, parent: str = Depends(current_parent), db: DB = Depends(_db), settings: Settings = Depends(get_settings)):
    kid = _kid(settings, kid_id)
    return lockdown_for(db, kid.id)


@router.put("/api/parent/kids/{kid_id}/lockdown")
def put_lockdown(kid_id: str, body: LockdownIn, parent: str = Depends(current_parent), db: DB = Depends(_db),
                 settings: Settings = Depends(get_settings)):
    """Turn the program allow-list on or off, or open or close the Steam store or community pages, on this kid's PCs."""
    kid = _kid(settings, kid_id)
    cur = lockdown_for(db, kid.id)
    if body.app_control is not None:
        cur["app_control"] = body.app_control
    if body.steam_store is not None:
        cur["steam_store"] = body.steam_store
        cur["steam_store_until"] = None   # closing it closes it now, also when a gift had it open for a while
    if body.steam_community is not None:
        cur["steam_community"] = body.steam_community
    return _save(db, kid.id, cur)


class AllowIn(BaseModel):
    path: str = Field(min_length=4, max_length=260)


@router.post("/api/parent/kids/{kid_id}/allowed-apps")
def allow_app(kid_id: str, body: AllowIn, parent: str = Depends(current_parent), db: DB = Depends(_db),
              settings: Settings = Depends(get_settings)):
    """Let one program (or everything in one folder) run on his PCs even though it isn't in an installed folder."""
    kid = _kid(settings, kid_id)
    path = clean_path(body.path)
    cur = lockdown_for(db, kid.id)
    if not any(a.lower() == path.lower() for a in cur["allowed"]):
        if len(cur["allowed"]) >= MAX_ALLOWED:
            raise HTTPException(422, f"That's {MAX_ALLOWED} programs already. Remove one first.")
        cur["allowed"].append(path)
    return _save(db, kid.id, cur)


@router.delete("/api/parent/kids/{kid_id}/allowed-apps")
def disallow_app(kid_id: str, path: str, parent: str = Depends(current_parent), db: DB = Depends(_db),
                 settings: Settings = Depends(get_settings)):
    kid = _kid(settings, kid_id)
    cur = lockdown_for(db, kid.id)
    cur["allowed"] = [a for a in cur["allowed"] if a.lower() != path.strip().lower()]
    return _save(db, kid.id, cur)
