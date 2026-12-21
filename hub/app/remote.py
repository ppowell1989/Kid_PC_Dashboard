"""Reaching the parent dashboard away from home.

The hub sits on the home network. Away from home a parent reaches it through an outside address (for this family a
Cloudflare Tunnel hostname that points at the hub). What is allowed from outside depends on remote_access:

- lan_only:  nothing but the friend pages (join links, voice, their pictures).
- parents:   also the parent dashboard and its API, behind the parents' own password. The kids' PCs, their setup page
             and the Chrome extension's reporting stay home-only: those only ever talk to the hub from inside the house.
- tailscale: like lan_only, plus Tailscale addresses.
- public:    everything (not recommended).

A parent switches between lan_only and parents on the dashboard (Connections, Away from home); that choice lives in the
database and wins over config.yaml, so another family's hub can do the same without anyone editing files.

Because the sign-in page can now be reached by anyone on the internet, signing in from outside is guarded more than
signing in at home: a cap on wrong passwords per address whatever name is tried, a pause on all outside sign-ins after
many wrong passwords in an hour (home keeps working), and an alert to the parents' phones on every outside sign-in.
"""
from __future__ import annotations

import re
import time

from fastapi import APIRouter, Depends, HTTPException, Request
from pydantic import BaseModel, Field

from .config import Settings, get_settings
from .db import DB
from .security import current_parent

router = APIRouter()

KV_MODE = "remote_access"
KV_ADDRESS = "remote_address"
SWITCHABLE = ("lan_only", "parents")

# Paths a parent away from home needs: the dashboard page, its scripts and styles, its API, and the app's
# "does this address answer" check. Everything else (/api/device, /api/setup, /setup, /api/ext…) stays home-only.
PARENT_PREFIXES = ("/api/parent/", "/static/", "/api/fix/")   # /api/fix: from outside only with the troubleshooting key (fix.py)
PARENT_EXACT = ("/", "/healthz", "/api/fix")

IP_TRIES = 12                    # wrong passwords from one outside address in LOGIN_WINDOW, whatever names are tried
OUTSIDE_TRIES_PER_HOUR = 30      # wrong passwords from all outside addresses together before outside sign-in pauses
PAUSE_SECONDS = 3600

_mode: str | None = None         # the dashboard's choice, read from the database at start and on every change
_outside_failures: list[float] = []
_paused_until = 0.0


def load(db: DB) -> None:
    global _mode
    row = db.one("SELECT value FROM kv WHERE key=?", (KV_MODE,))
    _mode = row["value"] if row and row["value"] in SWITCHABLE else None


def mode(settings: Settings) -> str:
    return _mode or settings.decisions.remote_access


def parent_path(path: str) -> bool:
    return path in PARENT_EXACT or path.startswith(PARENT_PREFIXES)


def came_from_outside(request: Request, settings: Settings) -> bool:
    from .security import is_home
    from .main import client_ip
    return not is_home(settings, client_ip(request))


def over_https(request: Request) -> bool:
    # The tunnel (and Caddy) end HTTPS and pass the request on as plain HTTP; they say so in these headers.
    if request.url.scheme == "https" or request.headers.get("x-forwarded-proto", "").lower() == "https":
        return True
    return '"scheme":"https"' in request.headers.get("cf-visitor", "").replace(" ", "")


# --------------------------------------------------------------------------- sign-in guard

def check_outside_login(ip_failures: int) -> None:
    """Before checking a password that came from outside. ip_failures: this address's recent wrong passwords, all names."""
    now = time.time()
    if now < _paused_until:
        mins = int((_paused_until - now) // 60) + 1
        raise HTTPException(429, f"Signing in from outside the house is paused for {mins} more minute{'' if mins == 1 else 's'} "
                                 "after many wrong passwords. It still works on the home Wi-Fi.")
    if ip_failures >= IP_TRIES:
        raise HTTPException(429, "Too many wrong passwords from this connection. Try again in a few minutes.")


def outside_failure(db: DB, settings: Settings) -> None:
    global _paused_until
    now = time.time()
    _outside_failures[:] = [t for t in _outside_failures if now - t < 3600] + [now]
    if len(_outside_failures) >= OUTSIDE_TRIES_PER_HOUR and now >= _paused_until:
        _paused_until = now + PAUSE_SECONDS
        _outside_failures.clear()
        _event(db, settings, "outside_signin_paused", f"{OUTSIDE_TRIES_PER_HOUR} wrong passwords in an hour")


def outside_signin(db: DB, settings: Settings, request: Request, parent: str) -> None:
    from .main import client_ip
    where = client_ip(request)
    country = request.headers.get("cf-ipcountry", "")
    if country and country not in ("XX", "T1"):
        where += f", {country}"
    _event(db, settings, "outside_signin", f"{parent} ({where})")


def _event(db: DB, settings: Settings, kind: str, detail: str) -> None:
    from . import rules
    # Hub events belong to no kid: kid_id is empty, so the kids' activity lists skip them; phone alerts pick them up.
    db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES(?,?,?,?)",
         ("", kind, detail[:200], rules.local_now(settings.timezone).isoformat(timespec="seconds")))


def reset_for_tests() -> None:
    global _paused_until, _mode
    _paused_until = 0.0
    _mode = None
    _outside_failures.clear()


# --------------------------------------------------------------------------- dashboard card

def _get_db() -> DB:
    from .main import get_db
    return get_db()


class RemoteIn(BaseModel):
    mode: str = Field(pattern=r"^(lan_only|parents)$")
    address: str = Field(default="", max_length=200)


def _clean_address(text: str) -> str:
    t = text.strip().rstrip("/")
    if not t:
        return ""
    if "://" not in t:
        t = "https://" + t
    if not re.fullmatch(r"https://[A-Za-z0-9.-]+\.[A-Za-z]{2,}(:\d{1,5})?", t):
        raise HTTPException(400, "The outside address looks like kids.example.com (a web address that uses https).")
    return t.lower()


@router.get("/api/parent/remote")
def remote_state(request: Request, parent: str = Depends(current_parent), db: DB = Depends(_get_db),
                 settings: Settings = Depends(get_settings)):
    addr = (db.one("SELECT value FROM kv WHERE key=?", (KV_ADDRESS,)) or {}).get("value", "")
    recent = db.q("SELECT kind, detail, at FROM events WHERE kid_id='' AND kind LIKE 'outside_signin%' ORDER BY id DESC LIMIT 10")
    m = mode(settings)
    return {"mode": m, "switchable": m in SWITCHABLE, "address": addr, "here": "outside" if came_from_outside(request, settings) else "home",
            "paused_minutes": max(0, int((_paused_until - time.time()) // 60) + 1) if time.time() < _paused_until else 0,
            "recent": recent}


@router.put("/api/parent/remote")
def remote_set(body: RemoteIn, request: Request, parent: str = Depends(current_parent), db: DB = Depends(_get_db),
               settings: Settings = Depends(get_settings)):
    if mode(settings) not in SWITCHABLE:
        raise HTTPException(400, f"config.yaml sets remote_access: {settings.decisions.remote_access}; change it there.")
    addr = _clean_address(body.address)
    for k, v in ((KV_MODE, body.mode), (KV_ADDRESS, addr)):
        db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", (k, v))
    load(db)
    return remote_state(request, parent, db, settings)
