"""Kids PC hub: rules, reporting, requests, and voice invites for the kids' PCs.

Three audiences:
  /api/device/*  the shell, admin helper and Chrome extension on each PC (Bearer device token)
  /api/parent/*  the parents' phone dashboard (session cookie)
  /join/*        friends joining voice and text chat from any browser (invite code)
"""
from __future__ import annotations

import asyncio
import json
import os
import re
import secrets
import time
from contextlib import asynccontextmanager
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Annotated, Literal
from urllib.parse import urlparse
from zoneinfo import ZoneInfo

import httpx
from fastapi import Depends, FastAPI, HTTPException, Request, Response
from fastapi.responses import FileResponse, HTMLResponse, JSONResponse
from fastapi.staticfiles import StaticFiles
from pydantic import BaseModel, BeforeValidator, Field

from . import adguard, adminask, calls, chat, fix, friends, gifts, lockdown, media, push, remote, consoles, discover, gamesearch, gmailapi, mailcodes, skylight, installs, purchases, retention, rules, steamlink, updates, xbox
from .config import Kid, Settings, get_settings
from .db import DB
from .security import (SESSION_COOKIE, SESSION_SECONDS, current_device, current_extension, current_parent, livekit_admin_token, livekit_token,
                       make_session, origin_allowed, verify_password)

STATIC = Path(__file__).parent / "static"
HEARTBEAT_COUNT_SECONDS = 50   # a heartbeat counts a minute only if the last counted one is this old


def get_db() -> DB:
    return app.state.db


def load_added_kids(db: DB, settings: Settings) -> None:
    """Kids added on the dashboard live in the database; config.yaml's kids keep working alongside them."""
    have = {k.id for k in settings.kids}
    for r in db.q("SELECT * FROM kids_added ORDER BY added_at"):
        if r["id"] not in have:
            settings.kids.append(Kid(id=r["id"], name=r["name"], device_token=r["device_token"], extension_token=r["extension_token"]))


@asynccontextmanager
async def lifespan(app: FastAPI):
    settings = get_settings()
    app.state.db = DB(os.environ.get("HUB_DB", "hub.db"))
    app.state.updates_dir = updates.update_dir(os.environ.get("HUB_DB", "hub.db"))
    # Chat pictures sit next to the database, so a backup of the data folder has them too.
    app.state.chat_dir = retention.PICTURES_DIR = Path(os.environ.get("HUB_DB", "hub.db")).resolve().parent / "chat-pictures"
    app.state.media = media.LocalStore(app.state.chat_dir)   # photos and clips stay on this box; screens get signed links
    load_added_kids(app.state.db, settings)
    friends.adopt(app.state.db)        # invites from before a friend had one link for every kid
    remote.load(app.state.db)          # the dashboard's away-from-home switch
    seed_playtimes(app.state.db, settings)
    tasks = []
    pollers_on = os.environ.get("HUB_DISABLE_POLLERS") != "1"
    tasks.append(asyncio.create_task(retention.prune_forever(app.state.db, lambda: rules.local_now(settings.timezone))))
    if settings.adguard.enabled and pollers_on:
        tasks.append(asyncio.create_task(adguard.poll_forever(app.state.db, settings)))
    if settings.updates.enabled and settings.updates.github_token and pollers_on:
        tasks.append(asyncio.create_task(updates.poll_forever(settings, app.state.updates_dir)))
    if settings.consoles.enabled and pollers_on:
        tasks.append(asyncio.create_task(consoles.sync_forever(
            app.state.db, settings, lambda kid: today_state(app.state.db, settings, kid), settings.consoles.poll_seconds)))
    if pollers_on:
        tasks.append(asyncio.create_task(skylight.refresh_forever(app.state.db)))
        tasks.append(asyncio.create_task(steamlink.keep_fresh(app.state.db, lambda: [k.id for k in settings.kids])))
        tasks.append(asyncio.create_task(purchases_forever(app.state.db)))
        tasks.append(asyncio.create_task(mailcodes.poll_forever(app.state.db)))
        tasks.append(asyncio.create_task(push.push_forever(app.state.db, settings)))   # phone alerts (Kids PC Parent app)
    yield
    for t in tasks:
        t.cancel()


app = FastAPI(title="Kids PC hub", lifespan=lifespan)
app.mount("/static", StaticFiles(directory=STATIC), name="static")
app.include_router(chat.router)
app.include_router(calls.router)
app.include_router(push.router)
app.include_router(remote.router)


@app.middleware("http")
async def remote_access_gate(request: Request, call_next):
    # A request that came in through Cloudflare (the tunnel) is from outside the house, even though
    # its last hop is a container on this machine. Cloudflare always sets this header itself.
    settings = get_settings()
    if not origin_allowed(settings, client_ip(request), request.url.path, remote.mode(settings)):
        return JSONResponse({"detail": "hub is home-network only"}, status_code=403)
    response = await call_next(request)
    # Pages and their scripts change with every hub update. Without this a browser keeps showing
    # its saved copy for a while; with it the browser asks each time and usually gets a quick "unchanged".
    # "private" is for Cloudflare, which the friend's page goes through: with "no-cache" alone it kept the
    # stylesheet and told browsers to hold it for 4 hours, so friends saw a new page with the old look.
    path = request.url.path
    if path == "/" or path.startswith(("/join/", "/static/")):
        response.headers.setdefault("Cache-Control", "no-cache, private")
    return response


# --------------------------------------------------------------------------- helpers

def rule_for(db: DB, kid: Kid, weekday: int) -> rules.DayRule:
    """The kid's playtime for a day of the week: the parents' saved rule, else config.yaml's defaults."""
    r = db.one("SELECT daily_minutes, bedtime, windows FROM playtimes WHERE kid_id=? AND weekday=?", (kid.id, weekday))
    if not r:
        return rules.default_rule(kid, weekday)
    return rules.DayRule(daily_minutes=r["daily_minutes"], bedtime=r["bedtime"], windows=[tuple(w) for w in json.loads(r["windows"])])


def seed_playtimes(db: DB, settings: Settings) -> None:
    """The DB owns every playtime rule. config.yaml's daily_minutes/bedtime only seed a kid's week the first
    time the hub sees that kid; after that, edits happen through the API (dashboard), never config.yaml."""
    for kid in settings.kids:
        for wd in range(7):
            r = rules.default_rule(kid, wd)
            db.x("""INSERT OR IGNORE INTO playtimes(kid_id,weekday,daily_minutes,bedtime,windows,updated_by)
                    VALUES(?,?,?,?,'[]','')""", (kid.id, wd, r.daily_minutes, r.bedtime))


def today_state(db: DB, settings: Settings, kid: Kid, now: datetime | None = None) -> rules.TimeState:
    now = now or rules.local_now(settings.timezone)
    day = rules.day_key(now)
    used = (db.one("SELECT minutes FROM usage WHERE kid_id=? AND day=?", (kid.id, day)) or {}).get("minutes", 0)
    used += consoles.console_minutes(db, kid.id, day)   # one daily budget: Switch play counts too
    g = db.one("SELECT COALESCE(SUM(minutes),0) AS m, MAX(until) AS u FROM grants WHERE kid_id=? AND day=?", (kid.id, day))
    # Extra time approved late at night may run past midnight, so last night's "play until" still counts.
    y = db.one("SELECT MAX(until) AS u FROM grants WHERE kid_id=? AND day=?", (kid.id, rules.day_key(now - timedelta(days=1))))
    untils = [u for u in (g["u"] if g else "", y["u"] if y else "") if u]
    late_until = datetime.fromisoformat(max(untils)) if untils else None
    p = db.one("SELECT until FROM pauses WHERE kid_id=?", (kid.id,))
    paused_until = datetime.fromisoformat(p["until"]) if p else None
    return rules.compute(day_rule(db, kid, now.date()), now, used, g["m"] if g else 0, late_until, paused_until,
                         rule_for=lambda d: day_rule(db, kid, d))


def date_change(db: DB, kid: Kid, day) -> dict | None:
    """A parent's change for this one date (holiday, vacation), if there is one."""
    return db.one("SELECT * FROM playtime_dates WHERE kid_id=? AND day=?", (kid.id, str(day)))


def day_rule(db: DB, kid: Kid, day) -> rules.DayRule:
    """The rule for a calendar date: a change saved for that date, else the usual rule for its weekday."""
    r = date_change(db, kid, day)
    if r:
        return rules.DayRule(daily_minutes=r["daily_minutes"], bedtime=r["bedtime"], windows=[tuple(w) for w in json.loads(r["windows"])])
    return rule_for(db, kid, day.weekday())


STEAM_ART = gamesearch.STEAM_ART


def epic_library(db: DB, kid_ids: list[str]) -> list[dict]:
    """Games on these kids' Epic accounts, as their PCs last read them from the Epic launcher. No duplicates."""
    out, seen = [], set()
    for k in kid_ids:
        row = db.one("SELECT value FROM kv WHERE key=?", (f"epic_library:{k}",))
        for g in json.loads(row["value"]) if row else []:
            if g.get("app", "").lower() not in seen:
                seen.add(g["app"].lower())
                out.append(g)
    return out


def with_art(g: dict) -> dict:
    """Games get their store art (gamesearch.art_for) unless the parent set a picture."""
    if not g.get("image_url"):
        g["image_url"] = gamesearch.art_for(g["launcher"], g["launch_ref"])
    return g


STEAM_CACHE_SECONDS = 24 * 3600
ADULT_DESCRIPTORS = {3, 4}   # Steam content descriptors: adult-only sexual content, frequent nudity/sexual content
# Steam store category ids (appdetails "categories"): how players can play together.
STEAM_ONLINE_TOGETHER = {38, 36}        # Online Co-op, Online PvP: each from his own PC
STEAM_SAME_SCREEN = {39, 24, 37}        # Shared/Split Screen Co-op, Shared/Split Screen, Shared/Split Screen PvP


def together_from_categories(ids: set[int]) -> str:
    """'online' if two PCs can play it together, else 'same_screen' if two can play on one PC, else ''."""
    return "online" if ids & STEAM_ONLINE_TOGETHER else "same_screen" if ids & STEAM_SAME_SCREEN else ""


async def steam_app(appid: str, db: DB | None = None) -> dict:
    """Store details for one Steam app, normalized: name, art, ESRB rating, age gate, adult flag.
    Cached in kv for a day. Best effort: {} if Steam is unreachable or the app doesn't exist."""
    key = f"steam:{appid}"
    if db:
        row = db.one("SELECT value FROM kv WHERE key=?", (key,))
        if row:
            cached = json.loads(row["value"])
            if time.time() - cached.get("_at", 0) < STEAM_CACHE_SECONDS and "together" in cached["app"]:
                return cached["app"]
    try:
        async with httpx.AsyncClient(timeout=6) as c:
            r = await c.get("https://store.steampowered.com/api/appdetails", params={"appids": appid, "l": "english", "cc": "US"})
            d = r.json().get(appid, {})
    except Exception:
        return {}
    if not d.get("success"):
        return {}
    data = d["data"]
    esrb = (data.get("ratings") or {}).get("esrb") or {}
    desc_ids = set((data.get("content_descriptors") or {}).get("ids") or [])
    raw_age = str(data.get("required_age") or "0").rstrip("+")
    age = int(raw_age) if raw_age.isdigit() else 0
    app_ = {
        "appid": appid, "name": data.get("name", ""), "type": data.get("type", ""),
        "image_url": data.get("header_image") or STEAM_ART.format(appid),
        "description": data.get("short_description", ""),
        "esrb": (esrb.get("rating") or "").upper(), "esrb_descriptors": esrb.get("descriptors", ""),
        "content_notes": (data.get("content_descriptors") or {}).get("notes") or "",
        "age": age, "adult": age >= 18 or bool(desc_ids & ADULT_DESCRIPTORS),
        "free": bool(data.get("is_free")),
        "price": ((data.get("price_overview") or {}).get("final_formatted") or ""),
        "together": together_from_categories({c.get("id") for c in data.get("categories") or [] if isinstance(c, dict)}),
    }
    if db:
        db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
             (key, json.dumps({"_at": time.time(), "app": app_})))
    return app_


def steam_app_cached(db: DB, appid: str) -> dict:
    """Store details already in the cache, without asking Steam (for code that mustn't wait on the internet)."""
    row = db.one("SELECT value FROM kv WHERE key=?", (f"steam:{appid}",))
    try:
        return json.loads(row["value"])["app"] if row else {}
    except (ValueError, KeyError):
        return {}


async def steam_lookup(appid: str) -> dict:
    """Name, header image and how it plays together (for add_game)."""
    a = await steam_app(appid)
    return {"name": a.get("name", ""), "header_image": a.get("image_url", ""), "together": a.get("together", "")} if a else {}


async def steam_store_search(q: str) -> list[dict]:
    try:
        async with httpx.AsyncClient(timeout=6) as c:
            r = await c.get("https://store.steampowered.com/api/storesearch/", params={"term": q[:100], "l": "english", "cc": "US"})
            return [i for i in r.json().get("items", []) if i.get("type") == "app"][:8]
    except Exception:
        return []


async def steam_search(q: str, db: DB, kid_safe: bool) -> list[dict]:
    items = await steam_store_search(q)
    details = await asyncio.gather(*(steam_app(str(i["id"]), db) for i in items))
    out = []
    for i, d in zip(items, details):
        d = d or {"appid": str(i["id"]), "name": i["name"], "image_url": STEAM_ART.format(i["id"]), "adult": False, "esrb": ""}
        if kid_safe and (d.get("adult") or d.get("type") not in ("game", None, "")):
            continue   # never show adult-only store pages, DLC or soundtracks on the kid's screen
        out.append(d)
    return out


NEW_GAME_DAYS = 14   # an approved game he hasn't played yet says "New" on his home screen for this long


def games_for(db: DB, settings: Settings, kid_id: str) -> list[dict]:
    """His approved games, with when he last played each (last_played, ISO or "") and whether it is new to him."""
    rows = db.q("""SELECT g.*, a.approved_at, p.last_at AS last_played, COALESCE(p.minutes, 0) AS minutes_played
                   FROM games g JOIN approvals a ON a.game_id = g.id
                   LEFT JOIN game_play p ON p.kid_id = a.kid_id AND p.game_id = g.id
                   WHERE a.kid_id=? ORDER BY g.title""", (kid_id,))
    if not settings.decisions.game_pass_enabled:
        rows = [r for r in rows if r["launcher"] != "gamepass"]
    cutoff = (datetime.now(timezone.utc) - timedelta(days=NEW_GAME_DAYS)).isoformat()
    for r in rows:
        approved_at = r.pop("approved_at") or ""
        r["last_played"] = r["last_played"] or ""
        r["new"] = not r["last_played"] and approved_at >= cutoff
    return [with_art(r) for r in rows]


def his_copy(mine: list[dict], refs: list[str], title: str) -> dict | None:
    """The game in his list (games_for) that a store listing is about, or None. The exact store entry counts first,
    then the same title from another store: approved on Epic, he needn't ask for it again on Steam."""
    refs = {r.lower() for r in refs}
    return next((g for g in mine if f"{g['launcher']}:{g['launch_ref']}".lower() in refs), None) \
        or next((g for g in mine if gamesearch.norm(g["title"]) == gamesearch.norm(title)), None)


CLOUDFLARE_FAMILY = {"servers": ["1.1.1.3", "1.0.0.3", "2606:4700:4700::1113", "2606:4700:4700::1003"],
                     "doh": "https://family.cloudflare-dns.com/dns-query"}


# Other engines are blocked so searches go through the chosen one (Bing and DuckDuckGo have AI answers too).
_OTHER_ENGINES = ["bing.com/search", "bing.com/chat", "duckduckgo.com", "search.yahoo.com", "yandex.com", "search.brave.com"]
SEARCH = {
    # udm=14 is Google's "Web" results view: no AI Overview, no AI Mode. Plain google.com/search is blocked,
    # so a search typed on google.com itself shows the blocked page; the address bar uses the URL below.
    "google_web": {"name": "Google", "url": "https://www.google.com/search?q={searchTerms}&udm=14&safe=active",
                   "block": ["google.com/search", *_OTHER_ENGINES], "allow": ["google.com/search?udm=14"]},
    "kiddle": {"name": "Kiddle", "url": "https://www.kiddle.co/s.php?q={searchTerms}",
               "block": ["google.com/search", *_OTHER_ENGINES], "allow": ["kiddle.co"]},
    "google": {"name": "Google", "url": "https://www.google.com/search?q={searchTerms}&safe=active",
               "block": _OTHER_ENGINES, "allow": []},
}


def dns_for(settings: Settings) -> dict:
    """DNS the kid PC must use. servers=[] means leave the PC's DNS alone; doh="" means Chrome secure DNS off."""
    mode = settings.dns_filter
    if mode == "adguard" and settings.adguard.dns_ip:
        return {"filter": "adguard", "servers": [settings.adguard.dns_ip], "doh": ""}
    if mode == "none":
        return {"filter": "none", "servers": [], "doh": ""}
    return {"filter": "cloudflare_family", **CLOUDFLARE_FAMILY}   # also the fallback if adguard has no IP yet


def allowed_sites(db: DB, settings: Settings) -> list[str]:
    extra = [r["domain"] for r in db.q("SELECT domain FROM sites ORDER BY domain")]
    return sorted(set(settings.allowed_sites) | set(extra))


_HOST = re.compile(r"^(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+[a-z][a-z0-9-]*[a-z0-9]$")


def site_asked_for(text: str, path: bool = False) -> str:
    """The website in what was asked for, as Chrome's rules want it: "https://www.Scratch.mit.edu/projects" is
    "scratch.mit.edu". Yes puts it on the allow-list, so anything that would open more than one site ("*", "com",
    "co.uk") is refused with a 422. path=True keeps the page's path, for opening just that part of a site."""
    text = text.strip()
    try:
        u = urlparse(text if "://" in text else "https://" + text)
        host = (u.hostname or "").removeprefix("www.").rstrip(".")
    except ValueError:
        host = ""
    parts = host.split(".")
    shared_ending = len(parts) == 2 and len(parts[1]) == 2 and parts[0] in ("co", "com", "org", "net", "gov", "edu", "ac")
    if len(host) > 200 or not _HOST.match(host) or shared_ending:
        raise HTTPException(422, "That isn't a website's address. It looks like scratch.mit.edu.")
    return host + (u.path.rstrip("/") if path else "")


def open_site(db: DB, domain: str, parent: str) -> None:
    """Puts a website on the allow-list, which every kid shares, and answers everyone who was waiting for it."""
    db.x("INSERT OR IGNORE INTO sites(domain) VALUES(?)", (domain,))
    for r in db.q("SELECT id, kid_id, asked_by FROM requests WHERE kind='site' AND state='pending' AND lower(detail)=?", (domain,)):
        db.x("UPDATE requests SET state='approved', decided_by=?, decided_at=datetime('now') WHERE id=?", (parent, r["id"]))
        if not r["asked_by"]:
            db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,'message',?,?)",
                 (r["kid_id"], f"Yes! {domain} is approved. You can open it in Chrome.", parent))


def kid_or_404(settings: Settings, kid_id: str) -> Kid:
    kid = settings.kid(kid_id)
    if not kid:
        raise HTTPException(404, "no such kid")
    return kid


# --------------------------------------------------------------------------- device API

def clipped(n: int):
    """A string the PC reports that is cut to n characters instead of refused. A refused field fails the PC's whole
    heartbeat, so one long installer message made the hub think the PC was off (Adam's PC, 2026-12-18)."""
    return Annotated[str, BeforeValidator(lambda v: v[:n] if isinstance(v, str) else v)]


class AppState(BaseModel):
    state: Literal["installed", "installing", "failed", "manual"]
    detail: clipped(300) = ""


class GameInstallState(BaseModel):
    state: Literal[installs.REPORTABLE]  # type: ignore[valid-type]
    detail: clipped(300) = ""
    done_bytes: int = Field(default=0, ge=0)
    total_bytes: int = Field(default=0, ge=0)
    retry: int = 0               # the "Try again" round this report belongs to; an older round's report is ignored
    stage: clipped(60) = ""   # what the store is doing right now, e.g. "Waiting for Steam", "Checking files"
    store_log: clipped(300) = ""   # the store's own last log lines about this game, as it wrote them


class EpicGameIn(BaseModel):
    """One game on the Epic account signed in on the PC, read from the Epic launcher's library cache there."""
    app: str = Field(pattern=r"^[A-Za-z0-9_-]{1,64}$")
    title: str = Field(min_length=1, max_length=120)
    image_url: str = Field(default="", max_length=500)


class SteamAccountIn(BaseModel):
    """The Steam account signed in on the PC, read from Steam's own files there."""
    id: str = Field(pattern=r"^7656\d{13}$")
    name: str = Field(default="", max_length=64)     # display name
    login: str = Field(default="", max_length=64)    # sign-in name


class Heartbeat(BaseModel):
    running: str = ""            # title of the foreground game/app, "" when on the home screen
    active: bool = False         # true when a game or Chrome is in use (counts against time)
    apps: dict[str, AppState] = Field(default_factory=dict)   # managed apps on this PC
    # Whether each store app on the PC is signed in (true/false; null = can't tell), so the PCs page can offer Sign in.
    signins: dict[Literal["steam", "battlenet", "epic", "minecraft"], bool | None] | None = None
    game_id: int | None = None   # catalogue id of the game in that title, when it is one
    voice: Literal["", "family", "friends"] = ""   # voice room the shell has open
    # Minutes played while the PC couldn't reach the hub (cable out, Wi-Fi off, hub down). The helper keeps
    # count and sends them with the first heartbeat that gets through, so going offline isn't free time.
    offline_minutes: int = Field(default=0, ge=0, le=24 * 60)
    finishing: bool = False      # his time is up and the game he was in may go on so he can finish the match
    games: dict[int, GameInstallState] = Field(default_factory=dict)   # approved games by catalogue id: where each stands on this PC
    disk_free_gb: float | None = Field(default=None, ge=0)              # free space on the drive games go to
    computer: clipped(64) = ""                                          # Windows' computer name, for the kid's PC page
    steam_account: SteamAccountIn | None = None                         # who Steam on the PC is signed in as
    # Games on the PC's Epic account, sent when the list changes. Checked one by one (EpicGameIn) in the heartbeat,
    # so one odd entry from Epic's files never makes the PC's whole check-in fail.
    epic_library: list | None = Field(default=None, max_length=300)


class KidRequest(BaseModel):
    kind: Literal["game", "time", "site"]
    detail: str = Field(min_length=1, max_length=200)
    note: str = Field(default="", max_length=500)
    ref: str = Field(default="", pattern=r"^((steam|battlenet|gamepass|epic|minecraft):[A-Za-z0-9_-]{1,64})?$")   # the exact game (and store) the kid picked from search
    points: int = Field(default=0, ge=0, le=100000)   # game requests: he offers his Skylight points for it (the hub works out how many)


class Visit(BaseModel):
    url: str = Field(max_length=2000)
    title: str = Field(default="", max_length=300)
    at: str                      # ISO time from the extension


def drivers_for(db: DB, kid_id: str) -> dict:
    """How the PC keeps its drivers current: on by default; nvidia_pin holds the NVIDIA driver at one version."""
    row = db.one("SELECT value FROM kv WHERE key=?", (f"drivers:{kid_id}",))
    d = json.loads(row["value"]) if row else {}
    return {"auto": bool(d.get("auto", True)), "nvidia_pin": str(d.get("nvidia_pin", ""))}


def auto_update(db: DB, kid_id: str) -> bool:
    """A parent chose "install updates as soon as they arrive" for this kid's PC. Off unless switched on."""
    return (db.one("SELECT value FROM kv WHERE key=?", (f"auto_update:{kid_id}",)) or {}).get("value") == "1"


def expire_time_asks(db: DB, settings: Settings) -> None:
    """More time is about today. One nobody answered goes at midnight: the kid can't ask again while it waits, and a
    yes the next morning would add minutes to the wrong day."""
    midnight = rules.local_now(settings.timezone).replace(hour=0, minute=0, second=0, microsecond=0)
    db.x("""UPDATE requests SET state='declined', decided_by='nobody in time', decided_at=datetime('now')
            WHERE kind='time' AND state='pending' AND created_at < ?""",
         (midnight.astimezone(ZoneInfo("UTC")).strftime("%Y-%m-%d %H:%M:%S"),))


@app.get("/api/device/rules")
def device_rules(kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    expire_time_asks(db, settings)
    st = today_state(db, settings, kid)
    games = games_for(db, settings, kid.id)
    # A game is no use without the program it installs through, so approving a Battle.net (or Epic) game is
    # enough to get that launcher put on the PC. Nobody has to remember to list it in managed_apps.
    managed = list(settings.managed_apps)
    for launcher in ("steam", "battlenet", "epic"):
        if launcher not in managed and any(g["launcher"] == launcher for g in games):
            managed.append(launcher)
    # Minecraft: Java comes through the Minecraft Launcher. Bedrock comes from the Microsoft Store instead (the launcher
    # the PC can install is Mojang's older one, which can't start today's Bedrock), and needs Xbox Gaming Services first.
    for edition, app_name in (("java", "minecraft"), ("bedrock", "gamingservices")):
        if app_name not in managed and any(g["launcher"] == "minecraft" and g["launch_ref"] == edition for g in games):
            managed.append(app_name)
    # Not the Xbox app (tried 2026-12-18): it never shows under the kid screen. Its sign-in, which Minecraft's licence
    # needs, is done on the Windows desktop a parent turns on from the PCs page.
    # The PC's install list: approved games the hub puts there by itself, and the "Try again" round of each.
    ids = {g["id"] for g in games}
    # For Steam games, whether his Steam account owns it (None: can't tell) and whether it's free: a free game that
    # isn't on his account yet needs Steam's own Install box once, which the PC opens by itself.
    by_id = {g["id"]: g for g in games}
    owns = steamlink.owned(db, kid.id)

    def item(r: dict) -> dict:
        out = {"game_id": r["game_id"], "retry": r["retry"] or 0}
        g = by_id[r["game_id"]]
        if g["launcher"] == "steam":
            out["owned"] = None if owns is None else g["launch_ref"] in owns
            out["free"] = bool(steam_app_cached(db, g["launch_ref"]).get("free"))
        return out
    install = [item(r) for r in db.q(
        """SELECT a.game_id, i.retry FROM approvals a LEFT JOIN game_installs i ON i.kid_id=a.kid_id AND i.game_id=a.game_id
           WHERE a.kid_id=? AND a.auto_install=1 AND COALESCE(i.remove,0)=0 ORDER BY a.game_id""", (kid.id,)) if r["game_id"] in ids]
    # Games a parent asked to take off the PC.
    uninstall = [{"game_id": r["game_id"], "retry": r["retry"] or 0} for r in db.q(
        "SELECT game_id, retry FROM game_installs WHERE kid_id=? AND remove=1 ORDER BY game_id", (kid.id,)) if r["game_id"] in ids]
    return {
        "kid": {"id": kid.id, "name": kid.name},
        "time": st.__dict__,
        "warning_minutes": rules.WARNING_MINUTES,
        "games": games,
        "web": {"mode": settings.decisions.web_mode, "allowed_sites": allowed_sites(db, settings), "dns": dns_for(settings),
                "search": SEARCH[settings.decisions.search]},
        "game_pass_enabled": settings.decisions.game_pass_enabled,
        "managed_apps": managed,
        "installs": install,
        "uninstalls": uninstall,
        "auto_update": auto_update(db, kid.id),
        "commands": db.q("SELECT id,kind,arg,created_by FROM commands WHERE kid_id=? AND state='pending' ORDER BY id", (kid.id,)),
        "pending_requests": db.q("SELECT id,kind,detail,state,created_at FROM requests WHERE kid_id=? AND state='pending' AND asked_by=''", (kid.id,)),
        # The friend's chat id, never the invite code: the PC has no use for the link, so a kid can't pass it on.
        "friends": [{"code": chat.friend_conv(r["code"]), "friend_name": r["friend_name"]}
                    for r in db.q("SELECT code,friend_name FROM invites WHERE kid_id=? AND revoked=0", (kid.id,))],
        "family": family_for(db, settings, kid),
        "family_voice": family_settings(db)["voice"],
        "timezone": settings.timezone,   # the PC's clock follows the hub, which decides "today" and bedtime
        "grace_minutes": settings.grace_minutes,   # a few minutes to finish the match when time runs out mid-game
        "finish_minutes": settings.finish_minutes,   # how long "Finish my game" can keep his game open after that
        "drivers": drivers_for(db, kid.id),   # NVIDIA and Windows Update drivers kept current by the helper
        # Skylight chore points he can spend on extra time (None when Skylight isn't linked for him)
        "points": skylight.offer(db, kid.id, rules.day_key(rules.local_now(settings.timezone)), st.lock_reason, st.minutes_to_stop),
        # Which programs may run in his account and whether the Steam store loads (lockdown.py)
        "lockdown": lockdown.lockdown_for(db, kid.id),
        "fix": fix.access_for(db, kid.id)["on"],   # troubleshooting access: the PC asks for jobs while it is on
    }


@app.post("/api/device/heartbeat")
def device_heartbeat(hb: Heartbeat, kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    now_ts = time.time()
    now = rules.local_now(settings.timezone)
    prev = db.one("SELECT counted_at FROM status WHERE kid_id=?", (kid.id,))
    counted_at = prev["counted_at"] if prev else 0
    # Finishing a match after his time ran out isn't counted, or the next minutes a parent gives him would go to it.
    # A parent's pause leaves his games open under the lock screen; those minutes aren't play either.
    before = today_state(db, settings, kid, now)
    paused = before.lock_reason == "paused"
    finishing = hb.finishing and before.locked and not paused
    if hb.active and not finishing and not paused and now_ts - counted_at >= HEARTBEAT_COUNT_SECONDS:
        db.x("""INSERT INTO usage(kid_id,day,minutes) VALUES(?,?,1)
                ON CONFLICT(kid_id,day) DO UPDATE SET minutes = minutes + 1""", (kid.id, rules.day_key(now)))
        counted_at = now_ts
    if hb.offline_minutes:
        db.x("""INSERT INTO usage(kid_id,day,minutes) VALUES(?,?,?)
                ON CONFLICT(kid_id,day) DO UPDATE SET minutes = minutes + excluded.minutes""", (kid.id, rules.day_key(now), hb.offline_minutes))
        db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES(?,?,?,?)",
             (kid.id, "offline_play", f"{hb.offline_minutes} min played while the PC couldn't reach the hub", now.isoformat()))
    for app_name, a in list(hb.apps.items())[:10]:
        db.x("""INSERT INTO device_apps(kid_id,app,state,detail,at) VALUES(?,?,?,?,?)
                ON CONFLICT(kid_id,app) DO UPDATE SET state=excluded.state, detail=excluded.detail, at=excluded.at""",
             (kid.id, app_name[:30], a.state, a.detail, now.isoformat()))
    save_install_reports(db, kid, hb, now)
    if hb.steam_account:
        steamlink.seen_on_pc(db, kid.id, hb.steam_account.model_dump())
    elif hb.signins and hb.signins.get("steam") is False:
        # Steam on this PC has no account at all (never signed in, or a new PC under the same kid): forget the one an
        # earlier PC reported, or the dashboard keeps saying "signed in on the PC" (Adam's account from the old test VM
        # was still shown on his real PC, 2026-12-18).
        steamlink.forget_seen(db, kid.id)
    if hb.epic_library is not None:
        lib = []
        for raw in hb.epic_library:
            try:
                g = EpicGameIn.model_validate(raw)
            except ValueError:
                continue
            lib.append({"app": g.app, "title": g.title, "image_url": g.image_url if g.image_url.startswith("https://") else ""})
        db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
             (f"epic_library:{kid.id}", json.dumps(lib)))
    sweep_purchases(db)   # a game a parent was buying that is now in his library or downloading: that purchase is done
    if hb.signins is not None:
        db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
             (f"signins:{kid.id}", json.dumps(hb.signins)))
    if hb.disk_free_gb is not None:
        db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
             (f"disk_free_gb:{kid.id}", f"{hb.disk_free_gb:.1f}"))
    st = today_state(db, settings, kid, now)
    game_id = hb.game_id if hb.game_id is not None and db.one("SELECT 1 FROM games WHERE id=?", (hb.game_id,)) else None
    if game_id is not None and not paused:
        # Per-game play: when he last played it (home screen order, "Played yesterday") and his minutes in it.
        counted = int(hb.active and counted_at == now_ts)
        db.x("""INSERT INTO game_play(kid_id,game_id,minutes,last_at) VALUES(?,?,?,?)
                ON CONFLICT(kid_id,game_id) DO UPDATE SET minutes = minutes + excluded.minutes, last_at = excluded.last_at""",
             (kid.id, game_id, counted, now.isoformat()))
    if hb.computer.strip():
        db.x("""INSERT INTO devices(kid_id,computer,first_seen,last_seen) VALUES(?,?,?,?)
                ON CONFLICT(kid_id,computer) DO UPDATE SET last_seen=excluded.last_seen""",
             (kid.id, hb.computer.strip(), now.isoformat(timespec="seconds"), now.isoformat(timespec="seconds")))
    if hb.running and hb.active and not paused:
        track_session(db, kid.id, "play", hb.running[:80], now)
    if hb.voice and not st.locked:
        track_session(db, kid.id, "voice", hb.voice, now)
    db.x("""INSERT INTO status(kid_id,seen_at,running,counted_at,locked,game_id,voice,finishing) VALUES(?,?,?,?,?,?,?,?)
            ON CONFLICT(kid_id) DO UPDATE SET seen_at=excluded.seen_at, running=excluded.running,
            counted_at=excluded.counted_at, locked=excluded.locked, game_id=excluded.game_id, voice=excluded.voice, finishing=excluded.finishing""",
         (kid.id, now.isoformat(), hb.running, counted_at, int(st.locked), game_id, hb.voice if not st.locked else "", int(finishing)))
    return {"time": st.__dict__}


SESSION_GAP = timedelta(minutes=3)   # check-ins come every minute or so; a longer gap starts a new stretch


def track_session(db: DB, kid_id: str, kind: str, what: str, now: datetime) -> None:
    """Grow the kid's current stretch of play (or of a voice call), or start a new one. Feeds Activity:
    "Played Minecraft 3:10 to 3:55 PM", "Voice call with friends, 25 min"."""
    last = db.one("SELECT id, what, ended_at FROM sessions WHERE kid_id=? AND kind=? ORDER BY id DESC LIMIT 1", (kid_id, kind))
    if last and last["what"] == what and now - datetime.fromisoformat(last["ended_at"]) <= SESSION_GAP:
        db.x("UPDATE sessions SET ended_at=? WHERE id=?", (now.isoformat(timespec="seconds"), last["id"]))
    else:
        at = now.isoformat(timespec="seconds")
        db.x("INSERT INTO sessions(kid_id,kind,what,started_at,ended_at) VALUES(?,?,?,?,?)", (kid_id, kind, what, at, at))


def save_install_reports(db: DB, kid: Kid, hb: Heartbeat, now: datetime) -> None:
    """Store where each approved game stands on the PC, and put the moments that matter in the activity feed."""
    approved = {r["game_id"]: r for r in db.q(
        """SELECT a.game_id, g.title, i.state, i.retry, i.stage, i.detail, i.done_bytes, i.at, i.changed_at, i.rate, i.remove
           FROM approvals a JOIN games g ON g.id=a.game_id
           LEFT JOIN game_installs i ON i.kid_id=a.kid_id AND i.game_id=a.game_id WHERE a.kid_id=?""", (kid.id,))}
    for gid, rep in list(hb.games.items())[:200]:
        cur = approved.get(gid)
        if cur is None:
            continue                       # not approved (any more): nothing to track
        if rep.retry < (cur["retry"] or 0):
            continue                       # from before the parent pressed Try again; the PC hasn't caught up
        moved = (rep.state, rep.stage, rep.detail, rep.done_bytes) != (cur["state"], cur["stage"] or "", cur["detail"] or "", cur["done_bytes"] or 0)
        changed_at = now.isoformat() if moved or not cur["changed_at"] else cur["changed_at"]
        rate = installs.speed(cur, rep.state, rep.done_bytes, now)
        db.x("""INSERT INTO game_installs(kid_id,game_id,state,detail,done_bytes,total_bytes,at,stage,changed_at,rate,store_log) VALUES(?,?,?,?,?,?,?,?,?,?,?)
                ON CONFLICT(kid_id,game_id) DO UPDATE SET state=excluded.state, detail=excluded.detail,
                done_bytes=excluded.done_bytes, total_bytes=excluded.total_bytes, at=excluded.at,
                stage=excluded.stage, changed_at=excluded.changed_at, rate=excluded.rate, store_log=excluded.store_log""",
             (kid.id, gid, rep.state, rep.detail, rep.done_bytes, rep.total_bytes, now.isoformat(), rep.stage, changed_at, rate, rep.store_log))
        if cur["remove"] and rep.state == "not_installed":
            # Taken off the PC as a parent asked. It stays approved; Install puts it back.
            db.x("UPDATE game_installs SET remove=0, retry=retry+1, state='not_installed' WHERE kid_id=? AND game_id=?", (kid.id, gid))
            db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES(?,?,?,?)", (kid.id, "game_removed", cur["title"], now.isoformat()))
            continue
        if rep.state != cur["state"] and cur["state"] is not None and rep.state in ("installed", "failed", "no_space", "not_owned", "needs_signin"):
            kind = "game_installed" if rep.state == "installed" else "game_install_" + ("failed" if rep.state == "failed" else rep.state)
            detail = f"{cur['title']}{': ' + rep.detail if rep.detail and rep.state != 'installed' else ''}"[:300]
            # The same problem said again (the PC went off and on, a Try again that hit the same wall) is one line
            # in Activity, not one per heartbeat flip. A day later it counts as news again.
            since = (now - timedelta(hours=24)).isoformat()
            if kind == "game_installed" or not db.one("SELECT 1 FROM events WHERE kid_id=? AND kind=? AND detail=? AND at>=?", (kid.id, kind, detail, since)):
                db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES(?,?,?,?)", (kid.id, kind, detail, now.isoformat()))


def known_price(db: DB, ref: str) -> tuple[str, bool]:
    """(price, free) for a store ref like "steam:620", from what the hub already knows; never waits on a store.
    Steam's price comes from its store page (cached); Minecraft has one list price; other stores: unknown ("")."""
    launcher, _, gid = ref.partition(":")
    if launcher == "steam":
        a = steam_app_cached(db, gid)
        return a.get("price", ""), bool(a.get("free"))
    if launcher == "minecraft":
        return purchases.MINECRAFT_PRICE, False
    return "", False


def points_offer(db: DB, kid_id: str, ref: str) -> dict | None:
    """What this game costs him in Skylight points, or None when it can't be paid for with points."""
    if not ref:
        return None
    price, free = known_price(db, ref)
    return skylight.game_offer(db, kid_id, price, free)


@app.post("/api/device/requests", status_code=201)
async def device_request(req: KidRequest, kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    if req.kind == "time" and not (req.detail.isdigit() and 1 <= int(req.detail) <= 240):
        raise HTTPException(422, "time requests carry minutes (1 to 240) as detail")
    if req.kind == "site":
        req.detail = site_asked_for(req.detail)
    if req.kind == "game" and req.ref and his_copy(games_for(db, settings, kid.id), [req.ref], req.detail):
        raise HTTPException(409, "You already have this one. Look in My games.")
    pts, price = 0, ""
    if req.kind == "game" and req.points:
        # He offers points: the hub works out the price again (it may have changed since his screen showed it) and
        # checks he has them, counting points already held for other games. Nothing is taken until a parent buys it.
        price, free = known_price(db, req.ref)
        if req.ref.startswith("steam:") and not price and not free:
            try:
                a = await asyncio.wait_for(steam_app(req.ref[6:], db), 6)
            except Exception:
                a = {}
            price, free = (a or {}).get("price", ""), bool((a or {}).get("free"))
        try:
            await skylight.balances(db)
        except skylight.SkylightError:
            pass
        o = skylight.game_offer(db, kid.id, price, free) if req.ref else None
        if o is None:
            raise HTTPException(400, "This game can't be bought with points. You can still ask Mom or Dad for it.")
        dup = db.one("SELECT points FROM requests WHERE kid_id=? AND kind='game' AND detail=? AND state='pending'", (kid.id, req.detail))
        if not o["can_pay"] and not (dup and dup["points"] >= o["points"]):
            raise HTTPException(400, o["why"] or "Can't check your points right now. Try again in a minute.")
        pts, price = o["points"], o["price"]
    if req.kind == "time":
        expire_time_asks(db, settings)
    # One ask for time at a time, whatever the minutes: asking for 15 and then 30 is the same question twice.
    dup = db.one("SELECT id, points FROM requests WHERE kid_id=? AND kind=? AND (detail=? OR kind='time') AND state='pending' AND asked_by=''", (kid.id, req.kind, req.detail))
    if dup:
        if pts and not dup["points"]:   # he asked before and now offers his points for it
            db.x("UPDATE requests SET points=?, price=?, ref=COALESCE(NULLIF(ref,''),?) WHERE id=?", (pts, price, req.ref, dup["id"]))
        return {"id": dup["id"], "duplicate": True, "points": pts or dup["points"]}
    rid = db.x("INSERT INTO requests(kid_id,kind,detail,note,ref,points,price) VALUES(?,?,?,?,?,?,?)",
               (kid.id, req.kind, req.detail, req.note, req.ref, pts, price))
    return {"id": rid, "points": pts}


@app.get("/api/device/games/search")
async def device_game_search(q: str, kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Game search for the kid's "Get more games" screen: Steam, Battle.net and (when it's on) PC Game Pass,
    one row per game, the same merge as the parent search. Each row carries the store it would come from
    ("battlenet:WoWC"), so the request names the exact game. Adult-only titles and non-games are left out.
    A game that is already his carries its game_id, so his screen offers Play instead of asking for it."""
    q = q.strip()[:100]
    if len(q) < 2:
        return []
    gp = settings.decisions.game_pass_enabled
    steam, xbox_cat = await asyncio.gather(steam_search(q, db, kid_safe=True),
                                           gamesearch.gamepass_catalogue(db) if gp else asyncio.sleep(0, None))
    rows = gamesearch.merge(q, steam, gamesearch.battlenet_search(q), gamesearch.xbox_search(q, xbox_cat or []), gp, {},
                            gamesearch.epic_search(q, epic_library(db, [kid.id])), gamesearch.minecraft_search(q))
    mine = games_for(db, settings, kid.id)
    out = []
    for r in rows:
        his = his_copy(mine, [f"{p['launcher']}:{p['launch_ref']}" for p in r["platforms"]], r["title"])
        if his:   # a parent said yes to it already, whatever its rating or default store
            out.append({"ref": f"{his['launcher']}:{his['launch_ref']}", "name": r["title"], "image_url": r["image_url"],
                        "esrb": r["esrb"], "description": (r["details"] or {}).get("description") or "",
                        "store": STORE_LABEL.get(his["launcher"], ""), "points": None, "game_id": his["id"]})
            continue
        if r["default"] is None or r["adult"]:
            continue
        p = r["platforms"][r["default"]]
        ref = f"{p['launcher']}:{p['launch_ref']}"
        out.append({"ref": ref, "name": r["title"], "image_url": r["image_url"],
                    "esrb": r["esrb"], "description": (r["details"] or {}).get("description") or "", "store": p["label"],
                    "points": points_offer(db, kid.id, ref), "game_id": None})
    return out


@app.get("/api/device/steam/search")
async def device_steam_search(q: str, kid: Kid = Depends(current_device), db: DB = Depends(get_db)):
    """Steam-only kid search, kept for helpers older than /api/device/games/search."""
    if len(q.strip()) < 2:
        return []
    return await steam_search(q, db, kid_safe=True)


@app.post("/api/device/visits", status_code=204)
def device_visits(visits: list[Visit], kid: Kid = Depends(current_extension), db: DB = Depends(get_db)):
    for v in visits[:200]:
        host = (urlparse(v.url).hostname or "").lower()
        if not host:
            continue
        db.x("INSERT INTO visits(kid_id,source,domain,url,title,at) VALUES(?,?,?,?,?,?)",
             (kid.id, "chrome", host, v.url, v.title, v.at))
    return Response(status_code=204)


class HistoryVisit(BaseModel):
    url: str = Field(max_length=2000)
    title: str = Field(default="", max_length=300)
    at: str


class HistorySearch(BaseModel):
    term: str = Field(max_length=300)
    at: str


class History(BaseModel):
    visits: list[HistoryVisit] = Field(default_factory=list)
    searches: list[HistorySearch] = Field(default_factory=list)


def is_flagged(term: str, words: list[str]) -> bool:
    t = " " + " ".join(term.lower().split()) + " "
    return any(f" {w.lower()}" in t for w in words)   # word starts, so "sex" flags "sexy" but not "essex"


@app.post("/api/device/history", status_code=204)
def device_history(h: History, kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Chrome history read by the helper on the PC: pages visited and search terms."""
    for v in h.visits[:500]:
        host = (urlparse(v.url).hostname or "").lower()
        if host:
            db.x("INSERT INTO visits(kid_id,source,domain,url,title,at) VALUES(?,?,?,?,?,?)", (kid.id, "chrome", host, v.url, v.title, v.at))
    for q in h.searches[:500]:
        flagged = is_flagged(q.term, settings.flag_words)
        db.x("INSERT OR IGNORE INTO searches(kid_id,term,at,flagged) VALUES(?,?,?,?)", (kid.id, q.term.strip(), q.at, int(flagged)))
    return Response(status_code=204)


class CommandResult(BaseModel):
    ok: bool
    result: str = Field(default="", max_length=500)


@app.post("/api/device/commands/{cid}")
def device_command_done(cid: int, r: CommandResult, kid: Kid = Depends(current_device), db: DB = Depends(get_db)):
    c = db.one("SELECT * FROM commands WHERE id=? AND kid_id=?", (cid, kid.id))
    if not c:
        raise HTTPException(404)
    db.x("UPDATE commands SET state=?, result=?, done_at=datetime('now') WHERE id=?", ("done" if r.ok else "failed", r.result, cid))
    return {}


DIAG_MAX = 800_000   # bytes of one PC check-up report (crash logs, temperatures and drivers make it bigger)


@app.post("/api/device/diagnostics")
async def device_diagnostics(request: Request, kid: Kid = Depends(current_device), db: DB = Depends(get_db)):
    """The PC's answer to a parent's (or a fixer's) "Check the PC" command: what the helper sees about the kid's
    session, each store (Steam's own log lines, its game manifests, who is signed in) and its own recent log. Kept
    only on the hub, newest one per kid, so a stuck install can be understood without anyone sitting at the PC."""
    body = await request.body()
    if len(body) > DIAG_MAX:
        raise HTTPException(413, "report too big")
    try:
        report = json.loads(body)
    except ValueError:
        raise HTTPException(422, "not JSON")
    if not isinstance(report, dict):
        raise HTTPException(422, "not an object")
    value = json.dumps({"at": datetime.now(timezone.utc).astimezone().isoformat(), "report": report})
    db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", (f"diag:{kid.id}", value))
    return Response(status_code=204)


class SteamGiftIn(BaseModel):
    """A package on the kid's Steam account that came as a gift: when he accepted it, and the app ids in it."""
    package: int
    at: int
    apps: list[int] = Field(max_length=200)


class SteamReport(BaseModel):
    gifts: list[SteamGiftIn] = Field(default_factory=list, max_length=500)
    family_view: list[int] | None = Field(default=None, max_length=5000)   # app ids Family View allows; null = it holds no games back


@app.post("/api/device/steam", status_code=204)
async def device_steam(body: SteamReport, kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """What Steam's own files on the PC say about his account. A game he accepted as a gift is approved and installs by itself."""
    gifts.save_family_view(db, kid.id, body.family_view)

    async def put_on(appid: str, info: dict) -> None:
        approve(db, kid.id, await add_game(db, Game(launcher="steam", launch_ref=appid, title=info["name"],
                                                    image_url=info.get("image_url", ""), together=info.get("together", ""))))

    await gifts.accepted(db, kid.id, [g.model_dump() for g in body.gifts], lambda a: steam_app(a, db), put_on,
                         rules.local_now(settings.timezone).isoformat())
    return Response(status_code=204)


class Event(BaseModel):
    kind: str = Field(min_length=1, max_length=40)
    detail: str = Field(default="", max_length=300)
    at: str


@app.post("/api/device/events", status_code=204)
def device_events(events: list[Event], kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    for e in events[:100]:
        if e.kind == "site_blocked":   # a site Chrome refused to open: it belongs with the pages on his Web page
            host = e.detail.strip().lower()
            if host:
                db.x("INSERT INTO visits(kid_id,source,domain,title,blocked,at) VALUES(?,'chrome',?,?,1,?)",
                     (kid.id, host, host, _hub_time(e.at, settings.timezone)))
            continue
        if e.kind == "steam_gift":     # Steam wants to show him a gift, and the store it is accepted on is closed
            gifts.ask(db, kid.id)
            continue
        if e.kind in SAME_AS_LAST_SKIPPED:
            last = db.one("SELECT detail FROM events WHERE kid_id=? AND kind=? ORDER BY at DESC, id DESC LIMIT 1", (kid.id, e.kind))
            if last and last["detail"] == e.detail:
                continue   # the helper says this on every start; only a change is news
        db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES(?,?,?,?)", (kid.id, e.kind, e.detail, _hub_time(e.at, settings.timezone)))
    return Response(status_code=204)


def _hub_time(at: str, tz: str) -> str:
    """The PC stamps events in UTC ("...+00:00") and the hub its own in local time ("...-05:00"). Activity sorts the
    text, so store both the same way (the hub's local offset) or a PC event can land hours out of place."""
    try:
        t = datetime.fromisoformat(at.replace("Z", "+00:00"))
    except ValueError:
        return at
    if t.tzinfo is None:
        return at
    now = datetime.now(timezone.utc)
    if t - now > timedelta(minutes=10):
        # The PC's clock is ahead (both real PCs ran ~15 h fast on their first night, 2026-12-17): its time would sit
        # at the top of Activity until that hour came round. Use the hub's own time instead.
        t = now
    try:
        return t.astimezone(ZoneInfo(tz)).isoformat()
    except Exception:
        return at


WEB_FILTER_WORDS = {"cloudflare_family": "family filter (blocks adult and harmful sites)", "adguard": "home network filter (AdGuard)",
                    "none": "no filter"}
# Events the PC repeats on every start (the web filter it set, the time zone it follows): kept once per change.
SAME_AS_LAST_SKIPPED = {"web_filter", "timezone_set"}
# Housekeeping no parent needs to read. Still stored (support and tests use them), never shown in Activity.
HIDDEN_EVENTS = {"battlenet_products", "timezone_set"}


@app.get("/api/device/update")
def device_update(arch: Literal["x64", "arm64"], kid: Kid = Depends(current_device)):
    """Latest PC build the hub has for this architecture; the helper compares the version with its own."""
    meta = updates.current(app.state.updates_dir, arch)
    if not meta:
        raise HTTPException(404, "no build on the hub yet")
    return meta


@app.get("/api/device/update/file")
def device_update_file(arch: Literal["x64", "arm64"], kid: Kid = Depends(current_device)):
    path = app.state.updates_dir / updates.ARCHES[arch]
    if not path.exists():
        raise HTTPException(404)
    return FileResponse(path, media_type="application/zip")


@app.get("/api/device/voice-token")
def device_voice_token(call: int = 0, kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """The kid's own token for his voice room, or for the room of a call he is in. One room per kid: friends join his room."""
    if today_state(db, settings, kid).locked:   # the helper checks too; the hub is the one that can't be skipped
        raise HTTPException(403, "Voice chat is off while the PC is locked.")
    room = calls.room_for(db, kid, call) if call else calls.kid_room(kid.id)
    if room == FAMILY_ROOM and not family_settings(db)["voice"]:
        raise HTTPException(403, "Family voice is turned off. Ask Mom or Dad.")
    calls.check_kid_fits(db, settings, kid, room)
    return {"url": settings.livekit.url, "room": room, "token": livekit_token(settings, f"kid-{kid.id}", kid.name, room)}


# Family: brothers see each other, join the same game, talk in one family voice room ----------

FAMILY_ROOM = calls.FAMILY_ROOM   # kid friend rooms are room-<kid id>, so this can't clash
# Calls between the kids start on: even side by side, brothers with headsets on can't hear each other over a game.
FAMILY_DEFAULTS = {"see": True, "join": True, "voice": True}
ONLINE_WINDOW = timedelta(minutes=3)


def family_settings(db: DB) -> dict:
    row = db.one("SELECT value FROM kv WHERE key='family'")
    saved = json.loads(row["value"]) if row else {}
    if saved.pop("v", 1) < 3:
        saved.pop("voice", None)   # saved while "off" was the default, along with another switch: nobody picked it
    return {**FAMILY_DEFAULTS, **saved}


def presence(db: DB, settings: Settings, kid: Kid) -> dict:
    """What one kid is up to right now, from his PC's last heartbeat."""
    s = db.one("SELECT * FROM status WHERE kid_id=?", (kid.id,))
    online = bool(s) and rules.local_now(settings.timezone) - datetime.fromisoformat(s["seen_at"]) < ONLINE_WINDOW
    return {"id": kid.id, "name": kid.name, "online": online,
            "running": s["running"] if online else "",
            "game_id": s["game_id"] if online else None,
            "voice": (s["voice"] or "") if online else "",
            "locked": bool(s["locked"]) if online else False}


NOW_WEB_WINDOW = timedelta(minutes=10)   # a page opened this recently counts as what he's on now


def _local_dt(at: str, tz: str) -> datetime | None:
    """A stored time as the hub's local time. PCs send their own offset; anything without one is already local."""
    try:
        t = datetime.fromisoformat(at.replace("Z", "+00:00"))
    except (TypeError, ValueError):
        return None
    return t.replace(tzinfo=ZoneInfo(tz)) if t.tzinfo is None else t.astimezone(ZoneInfo(tz))


def now_doing(db: DB, settings: Settings, kid: Kid, s: dict | None, online: bool, locked: bool, lock_reason: str = "") -> dict:
    """One line for the parent dashboard on what a kid is doing right now: "Playing World of Warcraft: Forever,
    for 25 min", "On the web: youtube.com", "On the home screen", "Offline, last on 9:12 PM". Built from his PC's
    last check-in, the current stretch of play, his newest Chrome page and the voice room his shell has open."""
    tz = settings.timezone
    now = rules.local_now(tz)
    seen = _local_dt(s["seen_at"], tz) if s else None
    out: dict = {"kind": "offline", "text": "Offline", "detail": "", "minutes": None, "image_url": "", "voice": "", "seen_at": s["seen_at"] if s else None}
    if not online:
        if seen:
            day = "" if seen.date() == now.date() else "yesterday " if (now.date() - seen.date()).days == 1 else seen.strftime("%a %b %-d ")
            out["detail"] = f"Last on {day}{seen.strftime('%-I:%M %p')}"
        return out
    running = (s["running"] or "").strip()
    finishing = locked and bool(s["finishing"]) and bool(running)
    out["finishing"] = finishing   # his time is up; the match he was in may end first
    if locked and not finishing:
        out.update(kind="locked", text="Locked", detail={"time": "Out of time for today", "bedtime": "Bedtime", "paused": "Paused by a parent",
                                                         "outside_hours": "Not play time"}.get(lock_reason, ""))
    elif running and running != "Chrome":
        out.update(kind="game", text=f"Playing {running}")
        if s["game_id"] is not None:
            g = db.one("SELECT image_url, launcher, launch_ref FROM games WHERE id=?", (s["game_id"],))
            if g:
                out["image_url"] = g["image_url"] or gamesearch.art_for(g["launcher"], g["launch_ref"])
    elif running == "Chrome":
        out.update(kind="web", text="On the web")
    else:
        out.update(kind="home", text="On the home screen")
    if out["kind"] in ("game", "web"):
        sess = db.one("SELECT started_at, ended_at FROM sessions WHERE kid_id=? AND kind='play' AND what=? ORDER BY id DESC LIMIT 1",
                      (kid.id, running[:80]))
        start, end = (_local_dt(sess["started_at"], tz), _local_dt(sess["ended_at"], tz)) if sess else (None, None)
        if start and end and now - end <= SESSION_GAP:
            out["minutes"] = max(1, int((now - start).total_seconds() // 60))
    if out["kind"] == "web":
        v = db.one("SELECT domain, title, at FROM visits WHERE kid_id=? AND source='chrome' ORDER BY at DESC, id DESC LIMIT 1", (kid.id,))
        at = _local_dt(v["at"], tz) if v else None
        if at and now - at <= NOW_WEB_WINDOW:
            out["text"] = f"On {v['domain'].removeprefix('www.')}"
            out["detail"] = (v["title"] or "")[:120]
    room = (s["voice"] or "") if not locked else ""
    if room and (who := calls.people_with(db, settings, kid)):
        out["voice"] = f"In a call with {', '.join(who)}"
    elif room == "family":
        others = [k.name for k in settings.kids if k.id != kid.id and presence(db, settings, k)["voice"] == "family"]
        out["voice"] = "In family voice" + (f" with {', '.join(others)}" if others else "")
    elif room == "friends":
        vs = db.one("SELECT started_at FROM sessions WHERE kid_id=? AND kind='voice' AND what='friends' ORDER BY id DESC LIMIT 1", (kid.id,))
        who = sorted({r["detail"] for r in db.q("SELECT detail, at FROM events WHERE kid_id=? AND kind='friend_joined_voice' AND at>=?",
                                                  (kid.id, ((_local_dt(vs["started_at"], tz) or now) - timedelta(minutes=2)).isoformat() if vs else now.isoformat()))})
        out["voice"] = "In a voice call" + (f" with {', '.join(who)}" if who else "")
    return out


def family_for(db: DB, settings: Settings, kid: Kid) -> list[dict]:
    """The other kids, as this kid's shell shows them. join_game is set only when the game his brother
    is playing is approved for him too (the same check the helper makes before installing)."""
    fam = family_settings(db)
    if not fam["see"]:
        return []
    mine = {g["id"]: g for g in games_for(db, settings, kid.id)}
    out = []
    for sib in settings.kids:
        if sib.id == kid.id:
            continue
        p = presence(db, settings, sib)
        game = db.one("SELECT * FROM games WHERE id=?", (p["game_id"],)) if p["game_id"] else None
        p["in_family_voice"] = p.pop("voice") == "family"
        p["game_title"] = game["title"] if game else ""
        p["join_game"] = mine.get(p["game_id"]) if fam["join"] and p["game_id"] and not p["locked"] else None
        # Not approved for him: the shell can turn the Join into a request to Mom or Dad.
        p["ask_ref"] = (f"{game['launcher']}:{game['launch_ref']}" if game and not p["join_game"]
                        and game["launcher"] in ("steam", "battlenet", "gamepass", "epic", "minecraft") else "")
        del p["game_id"]
        out.append(p)
    return out


@app.get("/api/device/family-voice-token")
def device_family_voice_token(kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """The family voice room: both kids (and nobody else) can join it without an invite link."""
    if not family_settings(db)["voice"]:
        raise HTTPException(403, "Family voice is turned off. Ask Mom or Dad.")
    if today_state(db, settings, kid).locked:
        raise HTTPException(403, "Voice chat is off while the PC is locked.")
    return {"url": settings.livekit.url, "room": FAMILY_ROOM,
            "token": livekit_token(settings, f"kid-{kid.id}", kid.name, FAMILY_ROOM)}


class FamilySettings(BaseModel):
    see: bool | None = None     # brothers see what each other is playing
    join: bool | None = None    # one-tap Join into the same game
    voice: bool | None = None   # family voice room


@app.get("/api/parent/family")
def parent_family(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kids = [presence(db, settings, k) for k in settings.kids]
    for k in kids:
        k["in_family_voice"] = k.pop("voice") == "family"
    games = [k["game_id"] for k in kids if k["game_id"]]
    together = len(games) > 1 and len(set(games)) == 1
    return {"settings": family_settings(db), "kids": kids, "playing_together": together, "calls": calls.going_on(db, settings),
            "voice_count": sum(k["in_family_voice"] for k in kids)}


@app.put("/api/parent/family")
def parent_set_family(f: FamilySettings, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    new = {**family_settings(db), **{k: v for k, v in f.model_dump().items() if v is not None}}
    db.x("INSERT INTO kv(key,value) VALUES('family',?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", (json.dumps({**new, "v": 3}),))
    if not new["voice"]:
        # Turned off mid-call: take the kids out of the room now. Best effort, LiveKit may be down.
        for k in settings.kids:
            try:
                httpx.post(f"{settings.livekit.api_url}/twirp/livekit.RoomService/RemoveParticipant",
                           json={"room": FAMILY_ROOM, "identity": f"kid-{k.id}"},
                           headers={"Authorization": f"Bearer {livekit_admin_token(settings, FAMILY_ROOM)}"}, timeout=3)
            except httpx.HTTPError:
                pass
    return new


# --------------------------------------------------------------------------- parent API

class Login(BaseModel):
    name: str
    password: str


# Wrong passwords, per device and name. The kids' PCs are on the same network as the hub, so the sign-in
# page is one address away from a kid who wants to guess Mom's password.
LOGIN_TRIES = 6
LOGIN_WINDOW_SECONDS = 10 * 60
_login_failures: dict[tuple[str, str], list[float]] = {}


def client_ip(request: Request) -> str:
    h = request.headers
    return h.get("cf-connecting-ip") or h.get("x-real-ip") or (request.client.host if request.client else "")


def check_password(name: str, password: str, request: Request, settings: Settings, db: DB):
    """The parent this name and password belong to, or a 401. Counts wrong tries; also used to confirm it's really them."""
    ip = client_ip(request)
    key = (ip, name.strip().lower()[:60])
    now_ts = time.time()
    recent = [t for t in _login_failures.get(key, []) if now_ts - t < LOGIN_WINDOW_SECONDS]
    outside = remote.came_from_outside(request, settings)
    if outside:   # anyone on the internet can reach this page now: also count every name tried from this address
        remote.check_outside_login(sum(1 for (a, _), ts in _login_failures.items() if a == ip
                                       for t in ts if now_ts - t < LOGIN_WINDOW_SECONDS))
    if len(recent) >= LOGIN_TRIES:
        wait = int((LOGIN_WINDOW_SECONDS - (now_ts - recent[0])) // 60) + 1
        raise HTTPException(429, f"Too many wrong passwords. Try again in {wait} minute{'' if wait == 1 else 's'}.")
    p = next((p for p in settings.parents if p.name.lower() == name.strip().lower()), None)
    if not p or not verify_password(password, p.password_hash):
        if len(_login_failures) > 5000:
            _login_failures.clear()   # never let a flood of made-up names grow this without limit
        _login_failures[key] = recent + [now_ts]
        if outside:
            remote.outside_failure(db, settings)
        raise HTTPException(401, "wrong name or password")
    _login_failures.pop(key, None)
    return p


@app.post("/api/parent/login")
def parent_login(body: Login, request: Request, response: Response, settings: Settings = Depends(get_settings), db: DB = Depends(get_db)):
    p = check_password(body.name, body.password, request, settings, db)
    if remote.came_from_outside(request, settings):
        remote.outside_signin(db, settings, request, p.name)
    secure = os.environ.get("HUB_SECURE_COOKIE") == "1" or remote.over_https(request)
    response.set_cookie(SESSION_COOKIE, make_session(settings, p.name), max_age=SESSION_SECONDS,
                        httponly=True, samesite="strict", secure=secure)
    return {"name": p.name}


@app.post("/api/parent/logout")
def parent_logout(response: Response):
    response.delete_cookie(SESSION_COOKIE)
    return {}


@app.get("/api/parent/overview")
def parent_overview(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    out = []
    for kid in settings.kids:
        s = db.one("SELECT * FROM status WHERE kid_id=?", (kid.id,))
        online = False
        if s:
            seen = datetime.fromisoformat(s["seen_at"])
            online = rules.local_now(settings.timezone) - seen < timedelta(minutes=3)
        out.append({
            "id": kid.id, "name": kid.name, "online": online,
            "running": s["running"] if s and online else "",
            "seen_at": s["seen_at"] if s else None,
            "time": (st := today_state(db, settings, kid)).__dict__,
            "now": now_doing(db, settings, kid, s, online, st.locked, st.lock_reason or ""),
            "consoles": consoles.console_today(db, kid.id, rules.day_key(rules.local_now(settings.timezone))),
            "pending": db.one("SELECT COUNT(*) n FROM requests WHERE kid_id=? AND state='pending'", (kid.id,))["n"],
            "apps": db.q("SELECT app,state,detail,at FROM device_apps WHERE kid_id=? ORDER BY app", (kid.id,)),
            "auto_update": auto_update(db, kid.id),
            "lockdown": lockdown.lockdown_for(db, kid.id),
            "fix": fix.access_for(db, kid.id),
            "warcraft": any(g["launcher"] == "battlenet" and g["launch_ref"].lower().startswith("wow") for g in games_for(db, settings, kid.id)),
            "signins": json.loads((db.one("SELECT value FROM kv WHERE key=?", (f"signins:{kid.id}",)) or {}).get("value") or "{}"),
            "installs": install_counts(installs_for(db, settings, kid, rules.local_now(settings.timezone))),
            "flagged_today": db.one("SELECT COUNT(*) n FROM searches WHERE kid_id=? AND flagged=1 AND at >= ?",
                                    (kid.id, rules.day_key(rules.local_now(settings.timezone))))["n"],
        })
    held = db.one("SELECT COUNT(*) n FROM chat WHERE held!='' AND removed_by=''")["n"]
    return {"parent": parent, "kids": out, "decisions": settings.decisions.model_dump(), "builds": updates.pipeline(), "held_pictures": held,
            "group_asks": db.one("SELECT COUNT(*) n FROM chat_group_asks WHERE state='pending'")["n"]}


def install_counts(pc: dict) -> dict:
    tones = [g["plain"]["tone"] for g in pc["games"]]
    return {"busy": tones.count("busy"), "needs": tones.count("needs") + tones.count("bad")}


@app.get("/api/parent/searches/{kid_id}")
def parent_searches(kid_id: str, limit: int = 200, days: int = 0,
                    parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid_or_404(settings, kid_id)
    return db.q("SELECT term, at, flagged FROM searches WHERE kid_id=? AND at >= ? ORDER BY at DESC LIMIT ?",
                (kid_id, since(settings, days), min(limit, 1000)))


def since(settings: Settings, days: int) -> str:
    """Start of the window the dashboard asked for: 1 = today, 7 = the last week, 0 = everything kept.
    A day prefix, so it compares against every timestamp shape in the DB (see retention._cutoff)."""
    if days <= 0:
        return ""
    return (rules.local_now(settings.timezone) - timedelta(days=days - 1)).strftime("%Y-%m-%d")


@app.get("/api/parent/visits/{kid_id}")
def parent_visits(kid_id: str, source: str | None = None, limit: int = 200, days: int = 0,
                  parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid_or_404(settings, kid_id)
    sql, args = "SELECT * FROM visits WHERE kid_id=? AND at >= ?", [kid_id, since(settings, days)]
    if source in ("chrome", "dns"):
        sql += " AND source=?"
        args.append(source)
    sql += " ORDER BY at DESC LIMIT ?"
    args.append(min(limit, 1000))
    return db.q(sql, args)


@app.get("/api/parent/requests")
def parent_requests(state: str = "pending", parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    adminask.expire(db)
    expire_time_asks(db, settings)
    rows = db.q("SELECT * FROM requests WHERE state=? ORDER BY created_at DESC LIMIT 100", (state,))
    for r in rows:
        if r["kind"] == "admin":
            r["admin"] = adminask.details(db, r["id"])
    return rows


class Decision(BaseModel):
    approve: bool
    minutes: int | None = Field(default=None, ge=1, le=240)     # for time requests, override the requested minutes
    game_id: int | None = None     # for game requests, the catalogue game to approve
    steam_appid: str | None = None  # ...or a Steam app to add to the catalogue and approve in one step
    ref: str = Field(default="", pattern=r"^((steam|battlenet|gamepass|epic|minecraft):[A-Za-z0-9_-]{1,64})?$")  # ...or any search result
    reason: str = Field(default="", max_length=200)   # shown to the kid, e.g. why it's a no
    always: bool = False           # for administrator requests: yes to this program every time


@app.post("/api/parent/requests/{rid}")
async def parent_decide(rid: int, d: Decision, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    adminask.expire(db)
    r = db.one("SELECT * FROM requests WHERE id=?", (rid,))
    if not r:
        raise HTTPException(404)
    if r["state"] != "pending":
        raise HTTPException(409, f"already {r['state']}")
    kid = kid_or_404(settings, r["kid_id"])
    if d.approve:
        if r["kind"] == "time":
            minutes = d.minutes or int(r["detail"])
            grant_time(db, settings, kid, minutes, parent)
        elif r["kind"] == "game":
            if d.game_id is None and d.steam_appid:
                d.ref = f"steam:{d.steam_appid}"
            if d.game_id is None and d.ref:
                d.game_id = await add_game_from_ref(db, settings, d.ref)
            if d.game_id is None:
                raise HTTPException(422, "pick or add the catalogue game to approve")
            approve(db, kid.id, d.game_id)
        elif r["kind"] == "admin":
            adminask.approve(db, kid.id, rid, d.always, parent)
        elif r["kind"] == "gift":
            lockdown.open_store_for(db, kid.id, gifts.OPEN_MINUTES)
    db.x("UPDATE requests SET state=?, decided_by=?, decided_at=datetime('now'), reason=? WHERE id=?",
         ("approved" if d.approve else "declined", parent, d.reason.strip(), rid))
    if r["kind"] == "site" and d.approve:
        open_site(db, r["detail"].lower(), parent)
    if r["asked_by"]:   # not his own ask (Claude, fixing something): nothing for him to hear
        return db.one("SELECT * FROM requests WHERE id=?", (rid,))
    # Tell the kid on his screen (same path as a parent's message).
    what = {"time": f"{d.minutes or r['detail']} more minutes", "site": r["detail"]}.get(r["kind"], r["detail"])
    if r["kind"] == "game" and d.approve and d.game_id:
        g = db.one("SELECT title FROM games WHERE id=?", (d.game_id,))
        what = g["title"] if g else what
    note = f" {parent} says: \"{d.reason.strip()}\"" if d.reason.strip() else ""
    # Points he offered for a game are only taken by Buy, so a plain yes or a no leaves them with him.
    kept = f" Your {r['points']} points weren't used." if r["kind"] == "game" and r.get("points") else ""
    if d.approve:
        where = {"game": " It's installing on your PC now. Look for it on your home screen.",
                 "site": " You can open it in Chrome."}.get(r["kind"], "")
        text = f"Yes! {what} is approved.{where}{kept}{note}"
        if r["kind"] == "admin":
            text = f"Yes! {what} can run now. If your game closed, open it again in a minute.{note}"
    else:
        text = f"Not this time: {what}.{kept}{note}"
    if r["kind"] == "gift":
        text = (f"Yes! Steam opens your gift when you're not in a game. You have {gifts.OPEN_MINUTES} minutes to accept it.{note}" if d.approve
                else f"Not now: your Steam gift stays waiting in Steam.{note}")
    db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,?,?,?)", (kid.id, "message", text[:300], parent))
    return db.one("SELECT * FROM requests WHERE id=?", (rid,))


def grant_time(db: DB, settings: Settings, kid: Kid, minutes: int, parent: str) -> int:
    now = rules.local_now(settings.timezone)
    st = today_state(db, settings, kid, now)
    until = ""
    # After bedtime, outside the play windows, or when the stop comes before the extra minutes run out,
    # the grant also lets him play past the stop until the minutes are used.
    if st.lock_reason in ("bedtime", "outside_hours") or st.minutes_to_stop < minutes:
        until = (now + timedelta(minutes=minutes)).isoformat()
    return db.x("INSERT INTO grants(kid_id,day,minutes,by,until) VALUES(?,?,?,?,?)",
                (kid.id, rules.day_key(now), minutes, parent, until))


class Grant(BaseModel):
    minutes: int = Field(gt=0, le=240)


@app.post("/api/parent/kids/{kid_id}/grant")
def parent_grant(kid_id: str, g: Grant, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid = kid_or_404(settings, kid_id)
    gid = grant_time(db, settings, kid, g.minutes, parent)
    return {**today_state(db, settings, kid).__dict__, "grant_id": gid}


@app.delete("/api/parent/kids/{kid_id}/grant/{grant_id}")
def parent_undo_grant(kid_id: str, grant_id: int, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Undo: take back extra time this parent just gave by hand (never minutes a kid paid for with Skylight points)."""
    kid = kid_or_404(settings, kid_id)
    day = rules.day_key(rules.local_now(settings.timezone))
    if not db.one("SELECT 1 FROM grants WHERE id=? AND kid_id=? AND day=? AND by=?", (grant_id, kid.id, day, parent)):
        raise HTTPException(404, "That time can't be taken back any more.")
    db.x("DELETE FROM grants WHERE id=?", (grant_id,))
    return today_state(db, settings, kid).__dict__


# Playtimes ------------------------------------------------------------------

HHMM = r"^([01]\d|2[0-3]):[0-5]\d$"


class PlayWindow(BaseModel):
    start: str = Field(pattern=HHMM)
    end: str = Field(pattern=r"^(([01]\d|2[0-3]):[0-5]\d|24:00)$")


class Playtime(BaseModel):
    days: list[int] = Field(min_length=1, max_length=7)       # 0 = Monday; save the same rule to each
    daily_minutes: int = Field(ge=0, le=24 * 60)
    bedtime: str = Field(default="", pattern=r"^(([01]\d|2[0-3]):[0-5]\d)?$")
    windows: list[PlayWindow] = Field(default_factory=list, max_length=8)


def playtime_json(db: DB, kid: Kid, weekday: int) -> dict:
    r = rule_for(db, kid, weekday)
    row = db.one("SELECT updated_by, updated_at FROM playtimes WHERE kid_id=? AND weekday=?", (kid.id, weekday))
    by = row["updated_by"] if row else ""
    return {"day": weekday, "name": rules.DAYS[weekday], "daily_minutes": r.daily_minutes, "bedtime": r.bedtime,
            "windows": [{"start": s, "end": e} for s, e in r.windows], "custom": bool(by), "updated_by": by}


@app.get("/api/parent/playtimes")
def parent_playtimes(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    today = rules.local_now(settings.timezone).weekday()
    return {"today": today, "kids": [{"id": k.id, "name": k.name, "days": [playtime_json(db, k, d) for d in range(7)]}
                                     for k in settings.kids]}


@app.put("/api/parent/playtimes/{kid_id}")
def parent_set_playtime(kid_id: str, p: Playtime, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid = kid_or_404(settings, kid_id)
    if any(d < 0 or d > 6 for d in p.days):
        raise HTTPException(422, "days are 0 (Monday) to 6 (Sunday)")
    wins = sorted((w.start, w.end) for w in p.windows)
    for s, e in wins:
        if e <= s:
            raise HTTPException(422, f"play time {s} to {e} ends before it starts")
    for (s1, e1), (s2, _) in zip(wins, wins[1:]):
        if s2 < e1:
            raise HTTPException(422, f"play times {s1}-{e1} and {s2} overlap")
    with db.tx() as c:
        for d in sorted(set(p.days)):
            c.execute("""INSERT INTO playtimes(kid_id,weekday,daily_minutes,bedtime,windows,updated_by,updated_at)
                         VALUES(?,?,?,?,?,?,datetime('now'))
                         ON CONFLICT(kid_id,weekday) DO UPDATE SET daily_minutes=excluded.daily_minutes, bedtime=excluded.bedtime,
                         windows=excluded.windows, updated_by=excluded.updated_by, updated_at=excluded.updated_at""",
                      (kid.id, d, p.daily_minutes, p.bedtime, json.dumps([list(w) for w in wins]), parent))
    return {"days": [playtime_json(db, kid, d) for d in range(7)], "time": today_state(db, settings, kid).__dict__}


# Remote control -------------------------------------------------------------

class Pause(BaseModel):
    minutes: int = Field(default=0, ge=0, le=24 * 60)   # 0 = until resumed (capped at end of day)


# Consoles (shared daily time) -----------------------------------------------

def consoles_on(settings: Settings) -> None:
    if not settings.consoles.enabled:
        raise HTTPException(404, "Consoles are turned off in config.yaml (consoles: enabled: false).")


@app.get("/api/parent/consoles")
def parent_consoles(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    consoles_on(settings)
    day = rules.day_key(rules.local_now(settings.timezone))
    link = db.one("SELECT provider,label,linked_by,linked_at,synced_at,error FROM console_links WHERE provider=?", (consoles.NINTENDO,))
    devices = []
    for d in db.q("SELECT * FROM console_devices WHERE provider=? ORDER BY name", (consoles.NINTENDO,)) if link else []:
        players = db.q("""SELECT p.player_id, p.nickname, p.kid_id, COALESCE(u.minutes,0) AS minutes, COALESCE(u.games,'[]') AS games
                          FROM console_players p LEFT JOIN console_usage u ON u.provider=p.provider AND u.device_id=p.device_id
                            AND u.player_id=p.player_id AND u.day=?
                          WHERE p.provider=? AND p.device_id=? ORDER BY p.nickname""", (day, consoles.NINTENDO, d["device_id"]))
        for p in players:
            p["games"] = json.loads(p["games"])
        devices.append({"device_id": d["device_id"], "name": d["name"], "model": d["model"], "limit_kid": d["limit_kid"],
                        "stop_game": bool(d["stop_game"]), "limit_now": d["limit_now"], "extra_time": bool(d["extra_time"]),
                        "stops_game": bool(d["stops_game"]), "players": players})
    xlink = db.one("SELECT provider,label,linked_by,linked_at,synced_at,error FROM console_links WHERE provider=?", (xbox.XBOX,))
    members = db.q("""SELECT p.player_id, p.nickname, p.role, p.kid_id, p.enforce, p.blocked, p.hub_block,
                        COALESCE(u.minutes,0) AS minutes, COALESCE(u.games,'[]') AS games
                      FROM console_players p LEFT JOIN console_usage u ON u.provider=p.provider AND u.device_id=p.device_id
                        AND u.player_id=p.player_id AND u.day=?
                      WHERE p.provider=? ORDER BY p.role DESC, p.nickname""", (day, xbox.XBOX)) if xlink else []
    for m in members:
        m["games"], m["enforce"], m["blocked"] = json.loads(m["games"]), bool(m["enforce"]), bool(m["blocked"])
    return {"kids": [{"id": k.id, "name": k.name} for k in settings.kids], "nintendo": link, "devices": devices,
            "xbox": xlink and {**xlink, "members": members}}


class ConsoleFinish(BaseModel):
    link: str = Field(min_length=10, max_length=4000)


@app.post("/api/parent/consoles/nintendo/start")
async def parent_nintendo_start(parent: str = Depends(current_parent), settings: Settings = Depends(get_settings)):
    consoles_on(settings)
    return {"login_url": await consoles.nintendo_start_login()}


@app.post("/api/parent/consoles/nintendo/finish")
async def parent_nintendo_finish(body: ConsoleFinish, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    consoles_on(settings)
    try:
        token, label = await consoles.nintendo_finish_login(body.link)
    except (consoles.LoginExpired, consoles.LoginRefused) as e:
        raise HTTPException(400, str(e))
    except Exception as e:
        raise HTTPException(400, f"Nintendo didn't accept that link ({type(e).__name__}). Tap Connect again and paste the new link.")
    now = rules.local_now(settings.timezone).isoformat()
    db.x("""INSERT INTO console_links(provider,token,label,linked_by,linked_at) VALUES(?,?,?,?,?)
            ON CONFLICT(provider) DO UPDATE SET token=excluded.token, label=excluded.label, linked_by=excluded.linked_by,
              linked_at=excluded.linked_at, error=''""", (consoles.NINTENDO, token, label, parent, now))
    await consoles.sync_once(db, settings, lambda kid: today_state(db, settings, kid))
    return parent_consoles(parent, db, settings)


@app.delete("/api/parent/consoles/nintendo", status_code=204)
async def parent_nintendo_unlink(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Forget the account. The Switch keeps whatever limit it has today; set it in Nintendo's app if needed."""
    consoles_on(settings)
    await consoles._drop_client()
    for t in ("console_links", "console_devices", "console_players", "console_usage"):
        db.x(f"DELETE FROM {t} WHERE provider=?", (consoles.NINTENDO,))


@app.post("/api/parent/consoles/sync")
async def parent_consoles_sync(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    consoles_on(settings)
    await consoles.sync_once(db, settings, lambda kid: today_state(db, settings, kid))
    await xbox.sync_once(db, settings, lambda kid: today_state(db, settings, kid))
    return parent_consoles(parent, db, settings)


class ConsolePlayer(BaseModel):
    kid_id: str = ""


@app.put("/api/parent/consoles/nintendo/devices/{device_id}/players/{player_id}")
def parent_console_player(device_id: str, player_id: str, body: ConsolePlayer, parent: str = Depends(current_parent),
                          db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    consoles_on(settings)
    if body.kid_id:
        kid_or_404(settings, body.kid_id)
    if not db.one("SELECT 1 FROM console_players WHERE provider=? AND device_id=? AND player_id=?", (consoles.NINTENDO, device_id, player_id)):
        raise HTTPException(404, "No such player")
    db.x("UPDATE console_players SET kid_id=? WHERE provider=? AND device_id=? AND player_id=?",
         (body.kid_id, consoles.NINTENDO, device_id, player_id))
    return parent_consoles(parent, db, settings)


class ConsoleDevice(BaseModel):
    limit_kid: str = ""        # '' = the hub leaves this console's limit alone
    stop_game: bool = True


@app.put("/api/parent/consoles/nintendo/devices/{device_id}")
async def parent_console_device(device_id: str, body: ConsoleDevice, parent: str = Depends(current_parent),
                                db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    consoles_on(settings)
    if body.limit_kid:
        kid_or_404(settings, body.limit_kid)
    if not db.one("SELECT 1 FROM console_devices WHERE provider=? AND device_id=?", (consoles.NINTENDO, device_id)):
        raise HTTPException(404, "No such console")
    db.x("UPDATE console_devices SET limit_kid=?, stop_game=? WHERE provider=? AND device_id=?",
         (body.limit_kid, int(body.stop_game), consoles.NINTENDO, device_id))
    if body.limit_kid:   # apply now rather than at the next poll
        await consoles.sync_once(db, settings, lambda kid: today_state(db, settings, kid))
    return parent_consoles(parent, db, settings)


# Xbox (Microsoft Family Safety); see xbox.py

@app.post("/api/parent/consoles/xbox/start")
def parent_xbox_start(parent: str = Depends(current_parent), settings: Settings = Depends(get_settings)):
    consoles_on(settings)
    return {"login_url": xbox.LOGIN_URL}


@app.post("/api/parent/consoles/xbox/finish")
async def parent_xbox_finish(body: ConsoleFinish, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    consoles_on(settings)
    if "code=" not in body.link:
        raise HTTPException(400, "That isn't the right address. After signing in, copy the address of the blank page: it contains \"code=\".")
    try:
        token, label = await xbox.finish_login(body.link)
    except Exception:
        raise HTTPException(400, "Microsoft didn't accept that address. Each one works once: tap Connect again, sign in, and paste the new one.")
    now = rules.local_now(settings.timezone).isoformat()
    db.x("""INSERT INTO console_links(provider,token,label,linked_by,linked_at) VALUES(?,?,?,?,?)
            ON CONFLICT(provider) DO UPDATE SET token=excluded.token, label=excluded.label, linked_by=excluded.linked_by,
              linked_at=excluded.linked_at, error=''""", (xbox.XBOX, token, label, parent, now))
    await xbox.sync_once(db, settings, lambda kid: today_state(db, settings, kid))
    return parent_consoles(parent, db, settings)


@app.delete("/api/parent/consoles/xbox", status_code=204)
async def parent_xbox_unlink(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Forget the account. Lifts any Xbox block the hub set first, so nobody is left locked out."""
    consoles_on(settings)
    link = db.one("SELECT token FROM console_links WHERE provider=?", (xbox.XBOX,))
    for m in db.q("SELECT player_id FROM console_players WHERE provider=? AND hub_block != ''", (xbox.XBOX,)) if link else []:
        try:
            await xbox.set_block(link["token"], m["player_id"], None)
        except Exception:
            pass   # unlinking must work even when Microsoft is unreachable
    await xbox.drop_client()
    for t in ("console_links", "console_devices", "console_players", "console_usage"):
        db.x(f"DELETE FROM {t} WHERE provider=?", (xbox.XBOX,))


class XboxMember(BaseModel):
    kid_id: str = ""
    enforce: bool = False      # block his Xbox while he is locked on the hub


@app.put("/api/parent/consoles/xbox/members/{member_id}")
async def parent_xbox_member(member_id: str, body: XboxMember, parent: str = Depends(current_parent),
                             db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    consoles_on(settings)
    if body.kid_id:
        kid_or_404(settings, body.kid_id)
    if not db.one("SELECT 1 FROM console_players WHERE provider=? AND player_id=?", (xbox.XBOX, member_id)):
        raise HTTPException(404, "No such family member")
    db.x("UPDATE console_players SET kid_id=?, enforce=? WHERE provider=? AND player_id=?",
         (body.kid_id, int(body.enforce and bool(body.kid_id)), xbox.XBOX, member_id))
    await xbox.sync_once(db, settings, lambda kid: today_state(db, settings, kid))   # lock or unlock now, not at the next poll
    return parent_consoles(parent, db, settings)


@app.post("/api/parent/kids/{kid_id}/pause")
def parent_pause(kid_id: str, p: Pause, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid = kid_or_404(settings, kid_id)
    now = rules.local_now(settings.timezone)
    until = now + timedelta(minutes=p.minutes) if p.minutes else now.replace(hour=23, minute=59, second=59)
    db.x("""INSERT INTO pauses(kid_id,until,by) VALUES(?,?,?)
            ON CONFLICT(kid_id) DO UPDATE SET until=excluded.until, by=excluded.by""", (kid.id, until.isoformat(), parent))
    return today_state(db, settings, kid).__dict__


@app.delete("/api/parent/kids/{kid_id}/pause")
def parent_resume(kid_id: str, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid = kid_or_404(settings, kid_id)
    db.x("DELETE FROM pauses WHERE kid_id=?", (kid.id,))
    return today_state(db, settings, kid).__dict__


class CommandIn(BaseModel):
    kind: Literal["message", "restart", "shutdown", "install_app", "open_signin", "diagnose", "update_drivers", "hwtest", "hwtest_stop", "desktop", "curseforge"]   # desktop, curseforge: arg = minutes or "off"; hwtest: arg = quick/full/long; open_signin: arg = steam/battlenet/epic/minecraft/xbox/msstore
    arg: str = Field(default="", max_length=300)


@app.post("/api/parent/kids/{kid_id}/commands", status_code=201)
def parent_command(kid_id: str, c: CommandIn, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid = kid_or_404(settings, kid_id)
    if c.kind == "message" and not c.arg.strip():
        raise HTTPException(422, "message is empty")
    # "kidspc" is the kid shell and helper themselves: put the waiting build in now.
    if c.kind == "install_app" and c.arg not in ("steam", "chrome", "battlenet", "epic", "minecraft", "gamingservices", "xbox", "curseforge", "kidspc"):
        raise HTTPException(422, "unknown app")
    if c.kind == "open_signin" and c.arg not in ("steam", "battlenet", "epic", "minecraft", "xbox", "msstore"):
        raise HTTPException(422, "unknown store")
    if c.kind in ("desktop", "curseforge") and not (c.arg == "off" or (c.arg.isdigit() and 1 <= int(c.arg) <= 120)):
        raise HTTPException(422, f"{c.kind} takes minutes (1-120) or off")
    if c.kind == "curseforge" and c.arg != "off" and today_state(db, settings, kid).locked:
        raise HTTPException(409, f"{kid.name}'s screen is locked right now. Give him some extra time first, then open CurseForge.")
    cid = db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,?,?,?)", (kid.id, c.kind, c.arg.strip(), parent))
    return {"id": cid}


@app.post("/api/parent/kids/{kid_id}/diagnostics", status_code=201)
def parent_diagnose(kid_id: str, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Ask the PC for a check-up report. It arrives within a minute while the PC is on; read it with GET."""
    kid = kid_or_404(settings, kid_id)
    cid = db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,?,?,?)", (kid.id, "diagnose", "", parent))
    return {"id": cid}


@app.get("/api/parent/kids/{kid_id}/diagnostics")
def parent_diagnostics(kid_id: str, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid = kid_or_404(settings, kid_id)
    row = db.one("SELECT value FROM kv WHERE key=?", (f"diag:{kid.id}",))
    return json.loads(row["value"]) if row else {"at": None, "report": None}


class DriversIn(BaseModel):
    auto: bool = True
    nvidia_pin: str = Field(default="", pattern=r"^(\d{3}\.\d{2})?$")


@app.get("/api/parent/kids/{kid_id}/drivers")
def parent_drivers(kid_id: str, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid = kid_or_404(settings, kid_id)
    return drivers_for(db, kid.id)


@app.put("/api/parent/kids/{kid_id}/drivers")
def parent_set_drivers(kid_id: str, body: DriversIn, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """auto: the PC updates its drivers by itself (default on). nvidia_pin "576.80": hold or roll back the NVIDIA
    graphics driver at that version (it must be one of NVIDIA's recent releases); "" follows NVIDIA's releases a week behind."""
    kid = kid_or_404(settings, kid_id)
    value = {"auto": body.auto, "nvidia_pin": body.nvidia_pin}
    db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", (f"drivers:{kid.id}", json.dumps(value)))
    return value


HWTEST_MAX = 2_000_000   # bytes of one hardware test report (a night of readings every 5 s, thinned by the PC)
HWTEST_PLANS = {"quick": "about 25 minutes", "full": "about 2.5 hours", "long": "about 6.5 hours"}


@app.post("/api/device/hwtest")
async def device_hwtest(request: Request, kid: Kid = Depends(current_device), db: DB = Depends(get_db)):
    """The PC's hardware test as it goes: each part's pass/warn/fail with reasons, temperatures, and the readings.
    The PC sends the whole report each time; the hub keeps the newest one per kid."""
    body = await request.body()
    if len(body) > HWTEST_MAX:
        raise HTTPException(413, "report too big")
    try:
        report = json.loads(body)
    except ValueError:
        raise HTTPException(422, "not JSON")
    if not isinstance(report, dict):
        raise HTTPException(422, "not an object")
    value = json.dumps({"at": datetime.now(timezone.utc).astimezone().isoformat(), "report": report})
    db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", (f"hwtest:{kid.id}", value))
    return Response(status_code=204)


class HwTestIn(BaseModel):
    plan: Literal["quick", "full", "long"] = "full"


@app.post("/api/parent/kids/{kid_id}/hwtest", status_code=201)
def parent_hwtest_start(kid_id: str, body: HwTestIn, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Start the hardware test (CPU, memory, graphics card, temperatures) on the kid's PC. The fans get loud and games
    would stutter, so it's for when nobody is using the PC."""
    kid = kid_or_404(settings, kid_id)
    cid = db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,?,?,?)", (kid.id, "hwtest", body.plan, parent))
    return {"id": cid, "takes": HWTEST_PLANS[body.plan]}


@app.delete("/api/parent/kids/{kid_id}/hwtest")
def parent_hwtest_stop(kid_id: str, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid = kid_or_404(settings, kid_id)
    cid = db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,?,?,?)", (kid.id, "hwtest_stop", "", parent))
    return {"id": cid}


@app.get("/api/parent/kids/{kid_id}/hwtest")
def parent_hwtest(kid_id: str, samples: bool = True, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """The newest hardware test report. samples=false leaves out the readings (for a quick look at the verdict)."""
    kid = kid_or_404(settings, kid_id)
    row = db.one("SELECT value FROM kv WHERE key=?", (f"hwtest:{kid.id}",))
    out = json.loads(row["value"]) if row else {"at": None, "report": None}
    if not samples and out.get("report"):
        out["report"].pop("samples", None)
    return out


class AutoUpdateIn(BaseModel):
    on: bool


@app.put("/api/parent/kids/{kid_id}/auto-update")
def parent_auto_update(kid_id: str, body: AutoUpdateIn, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """On: a new build goes in as soon as it arrives, signing the kid out for a minute unless a game is running.
    Off (the default): it waits for the next restart or sign-in."""
    kid = kid_or_404(settings, kid_id)
    db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
         (f"auto_update:{kid.id}", "1" if body.on else "0"))
    return {"auto_update": body.on}


@app.get("/api/parent/kids/{kid_id}/activity")
def parent_activity(kid_id: str, limit: int = 50, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid_or_404(settings, kid_id)
    rows = db.q("SELECT kind, detail, at FROM events WHERE kid_id=? ORDER BY at DESC, id DESC LIMIT ?", (kid_id, min(limit, 500) * 4))
    events, prev_filter = [], {}
    for e in reversed(rows):            # oldest first, so a repeated web filter line is dropped after its first
        if e["kind"] in HIDDEN_EVENTS:
            continue
        if e["kind"] == "web_filter":
            if prev_filter.get("v") == e["detail"]:
                continue
            prev_filter["v"] = e["detail"]
            e = {**e, "detail": WEB_FILTER_WORDS.get(e["detail"], e["detail"])}
        events.append(e)
    events = events[::-1][:min(limit, 500)]
    cmds = db.q("SELECT kind, arg, state, result, created_by, created_at, done_at FROM commands WHERE kid_id=? ORDER BY id DESC LIMIT 20", (kid_id,))
    return {"events": events, "commands": cmds}


# Installs: every PC, every approved game, where it stands -----------------------------------

def installs_for(db: DB, settings: Settings, kid: Kid, now: datetime) -> dict:
    s = db.one("SELECT seen_at FROM status WHERE kid_id=?", (kid.id,))
    on = installs.online(s["seen_at"] if s else None, now)
    launchers = {a["app"]: a for a in db.q("SELECT app,state,detail,at FROM device_apps WHERE kid_id=?", (kid.id,))}
    rows = db.q("""SELECT g.id AS game_id, g.title, g.launcher, g.launch_ref, g.image_url, a.auto_install AS install,
                          i.state, i.detail, i.done_bytes, i.total_bytes, i.at, i.retry, i.stage, i.changed_at, i.rate, i.store_log, i.remove
                   FROM approvals a JOIN games g ON g.id=a.game_id
                   LEFT JOIN game_installs i ON i.kid_id=a.kid_id AND i.game_id=a.game_id
                   WHERE a.kid_id=? ORDER BY g.title""", (kid.id,))
    if not settings.decisions.game_pass_enabled:
        rows = [r for r in rows if r["launcher"] != "gamepass"]
    games = []
    acct = steamlink.account(db, kid.id)
    owns = steamlink.owned(db, kid.id)
    allowed = gifts.family_view(db, kid.id)
    buying = {p["game_id"]: p for p in db.q("SELECT id, game_id, started_by, started_at FROM purchases WHERE kid_id=? AND state='started'", (kid.id,))}
    for r in rows:
        r = with_art(r)
        r["buying"] = buying.get(r["game_id"])
        r["install"] = bool(r["install"])
        r["remove"] = bool(r["remove"])
        if r["launcher"] == "steam":
            r["owned"] = None if owns is None else r["launch_ref"] in owns
            r["free"] = bool(steam_app_cached(db, r["launch_ref"]).get("free"))
            r["family_view_blocked"] = allowed is not None and r["launch_ref"] not in allowed
            r["steam_name"] = (acct or {}).get("name") or (acct or {}).get("login") or ""
        r["state"] = r["state"] or ("queued" if r["install"] else "not_installed")
        r["plain"] = installs.plain(r, kid.name, on, launchers.get(installs.app_of(r)))
        r["plain"]["since"] = installs.since(r, now)
        games.append(r)
    free = (db.one("SELECT value FROM kv WHERE key=?", (f"disk_free_gb:{kid.id}",)) or {}).get("value")
    return {"id": kid.id, "name": kid.name, "online": on, "seen_at": s["seen_at"] if s else None,
            "disk_free_gb": float(free) if free else None,
            "launchers": [{"app": k, "state": v["state"], "detail": v["detail"]} for k, v in sorted(launchers.items())
                          if k in ("steam", "battlenet", "epic", "minecraft", "gamingservices", "xbox", "chrome")],
            "steam": installs.steam_line(acct, steamlink.owned_info(db, kid.id), steamlink.has_key(db), kid.name),
            "games": games}


@app.get("/api/parent/installs")
def parent_installs(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """The parents' view of every PC, like an IT office's: each approved game, installed or how far along, and what to do if stuck."""
    now = rules.local_now(settings.timezone)
    pcs = [installs_for(db, settings, kid, now) for kid in settings.kids]
    return {"summary": installs.summary(pcs), "pcs": pcs, "hub": hub_status()}


def hub_version() -> str:
    return os.environ.get("HUB_VERSION", "dev")


def hub_status() -> dict:
    """For the PCs page: which version the hub runs, what the self-updater last did, and whether main is ahead."""
    out = {"version": hub_version(), "self_update": False}
    state = Path(os.environ.get("HUB_DB", "hub.db")).resolve().parent / "hub-update.json"
    try:
        s = json.loads(state.read_text())
        out["self_update"] = True
        for k in ("result", "message", "title", "updated_at", "checked_at", "failed_version", "failed_title"):
            if s.get(k):
                out[k] = s[k]
    except (OSError, ValueError):
        pass
    head = updates.seen.get("head", "")
    if head and out["version"] != "dev" and head != out["version"] and head != out.get("failed_version"):
        out["behind"] = {"version": head, "title": updates.seen.get("head_title", "")}
    return out


class InstallIn(BaseModel):
    install: bool


@app.put("/api/parent/installs/{kid_id}/{gid}")
def parent_set_install(kid_id: str, gid: int, body: InstallIn, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Install: put an approved game on the PC now. Off: stop pushing it (it stays approved, and stays on the PC if it got there)."""
    kid = kid_or_404(settings, kid_id)
    if not db.one("SELECT 1 FROM approvals WHERE kid_id=? AND game_id=?", (kid.id, gid)):
        raise HTTPException(404, "that game isn't approved for him")
    if body.install:
        approve(db, kid.id, gid)
    else:
        db.x("UPDATE approvals SET auto_install=0 WHERE kid_id=? AND game_id=?", (kid.id, gid))
    return {"install": body.install}


@app.post("/api/parent/installs/{kid_id}/{gid}/remove")
def parent_remove_install(kid_id: str, gid: int, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Take a game off the PC, the way an IT office pulls software back. It stays approved: Install puts it back."""
    kid = kid_or_404(settings, kid_id)
    if not db.one("SELECT 1 FROM approvals WHERE kid_id=? AND game_id=?", (kid.id, gid)):
        raise HTTPException(404, "that game isn't approved for him")
    db.x("UPDATE approvals SET auto_install=0 WHERE kid_id=? AND game_id=?", (kid.id, gid))
    db.x("""INSERT INTO game_installs(kid_id,game_id,state,remove) VALUES(?,?,'removing',1) ON CONFLICT(kid_id,game_id)
            DO UPDATE SET remove=1, retry=retry+1, state='removing', detail='', stage='', done_bytes=0, total_bytes=0""", (kid.id, gid))
    return installs_for(db, settings, kid, rules.local_now(settings.timezone))


# Steam accounts: which account each PC uses, and what it owns -------------------------------

class SteamLinkIn(BaseModel):
    api_key: str | None = Field(default=None, pattern=r"^[A-Fa-f0-9]{32}$")   # a Steam Web API key is 32 hex digits
    kid_id: str | None = None
    account: str | None = Field(default=None, max_length=200)   # profile link, SteamID64 or custom URL name; "" = go by the PC


def steam_link_view(db: DB, settings: Settings) -> dict:
    kids = []
    for k in settings.kids:
        info = steamlink.owned_info(db, k.id)
        kids.append({"id": k.id, "name": k.name, "account": steamlink.account(db, k.id),
                     "manual": bool(steamlink.settings(db).get("ids", {}).get(k.id)),
                     "owned_count": info.get("count"), "private": bool(info.get("private")), "error": info.get("error", ""),
                     "line": installs.steam_line(steamlink.account(db, k.id), info, steamlink.has_key(db), k.name)})
    return {"has_key": steamlink.has_key(db), "kids": kids}


@app.get("/api/parent/steam")
def parent_steam(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """The Connections card: the Steam Web API key (never sent back), and each kid's Steam account and game count."""
    return steam_link_view(db, settings)


@app.put("/api/parent/steam")
async def parent_set_steam(body: SteamLinkIn, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    if body.api_key:
        steamlink.set_key(db, body.api_key.lower())
    if body.kid_id is not None and body.account is not None:
        kid = kid_or_404(settings, body.kid_id)
        try:
            steamlink.set_manual(db, kid.id, await steamlink.resolve(db, body.account) if body.account.strip() else None)
        except ValueError as e:
            raise HTTPException(400, str(e)) from e
    for k in settings.kids:
        await steamlink.refresh(db, k.id, force=True)
    return steam_link_view(db, settings)


@app.delete("/api/parent/steam")
def parent_unlink_steam(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Forget the API key and the game lists. The accounts the PCs report keep showing."""
    steamlink.set_key(db, None)
    for k in settings.kids:
        db.x("DELETE FROM kv WHERE key=?", (f"steam_owned:{k.id}",))
    return steam_link_view(db, settings)


@app.post("/api/parent/installs/{kid_id}/{gid}/retry")
def parent_retry_install(kid_id: str, gid: int, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Try again: the PC starts this game's install over (restarting the store app if it has to), and its launcher too if that failed."""
    kid = kid_or_404(settings, kid_id)
    g = db.one("SELECT g.launcher, g.launch_ref FROM approvals a JOIN games g ON g.id=a.game_id WHERE a.kid_id=? AND a.game_id=?", (kid.id, gid))
    if not g:
        raise HTTPException(404, "that game isn't approved for him")
    approve(db, kid.id, gid)
    db.x("UPDATE game_installs SET retry=retry+1, state='queued', detail='', done_bytes=0, total_bytes=0 WHERE kid_id=? AND game_id=? AND state!='installed'",
         (kid.id, gid))
    app_name = installs.app_of(g)
    launcher = db.one("SELECT state FROM device_apps WHERE kid_id=? AND app=?", (kid.id, app_name))
    if launcher and launcher["state"] == "failed":
        db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,?,?,?)", (kid.id, "install_app", app_name, parent))
    return installs_for(db, settings, kid, rules.local_now(settings.timezone))


# Catalogue ------------------------------------------------------------------

class Game(BaseModel):
    title: str = Field("", max_length=120)  # blank for a Steam game: looked up from the store
    launcher: Literal["steam", "battlenet", "gamepass", "direct", "epic", "minecraft"]
    launch_ref: str = Field(min_length=1, max_length=300)
    rating: str = ""
    image_url: str = ""
    approved_for: list[str] = Field(default_factory=list)
    together: Literal["", "online", "same_screen"] | None = None   # None: read it from the store (Steam), else none


class GameEdit(BaseModel):
    together: Literal["", "online", "same_screen"]


@app.get("/api/parent/games")
def parent_games(parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    """The catalogue, with who each game is approved for and, per kid, where it stands on his PC and how much he plays it."""
    games = db.q("SELECT * FROM games ORDER BY title")
    appr = db.q("SELECT * FROM approvals")
    inst = {(r["kid_id"], r["game_id"]): r["state"] for r in db.q("SELECT kid_id, game_id, state FROM game_installs")}
    play = {(r["kid_id"], r["game_id"]): r for r in db.q("SELECT kid_id, game_id, minutes, last_at FROM game_play")}
    buying = {(r["kid_id"], r["game_id"]) for r in db.q("SELECT kid_id, game_id FROM purchases WHERE state='started'")}
    owns: dict[str, set[str] | None] = {}

    def owned(kid_id: str, g: dict) -> bool | None:
        """Whether his account has it, where the hub can tell (Steam with the API key; his Epic library)."""
        if g["launcher"] == "steam":
            if kid_id not in owns:
                owns[kid_id] = steamlink.owned(db, kid_id)
            return None if owns[kid_id] is None else g["launch_ref"] in owns[kid_id]
        if g["launcher"] == "epic" and g["launch_ref"].lower() in epic_apps(db, kid_id):
            return True
        return None
    for g in games:
        g["approved_for"] = [a["kid_id"] for a in appr if a["game_id"] == g["id"]]
        g["kids"] = {k: {"install": inst.get((k, g["id"]), ""),
                         "minutes": (play.get((k, g["id"])) or {}).get("minutes", 0),
                         "last_played": (play.get((k, g["id"])) or {}).get("last_at", ""),
                         "owned": owned(k, g), "buying": (k, g["id"]) in buying,
                         "free": g["launcher"] == "steam" and bool(steam_app_cached(db, g["launch_ref"]).get("free"))}
                     for k in g["approved_for"]}
        with_art(g)
    return games


# Ideas ----------------------------------------------------------------------

def ideas_cap(db: DB, kid_id: str) -> str:
    v = (db.one("SELECT value FROM kv WHERE key=?", (f"ideas_rating:{kid_id}",)) or {}).get("value")
    return v if v in discover.CAPS else discover.DEFAULT_CAP


_steam_quiet_until = 0.0


async def ideas_with_details(db: DB) -> list[dict]:
    """The idea list with Steam's own name, art, rating and blurb where the hub can get them (cached a day).
    A slow or unreachable Steam only means the written-in title and rating are used."""
    global _steam_quiet_until
    ideas = discover.all_ideas()
    quiet = time.time() < _steam_quiet_until   # Steam didn't answer lately: use what's cached, don't wait on it again

    async def details(i: dict) -> dict:
        if i["launcher"] != "steam":
            return {}
        if quiet:
            row = db.one("SELECT value FROM kv WHERE key=?", (f"steam:{i['launch_ref']}",))
            return json.loads(row["value"])["app"] if row else {}
        try:
            return await asyncio.wait_for(steam_app(i["launch_ref"], db), 5)
        except Exception:
            return {}
    found = await asyncio.gather(*(details(i) for i in ideas))
    if not quiet and not any(found):
        _steam_quiet_until = time.time() + 600
    for i, d in zip(ideas, found):
        i["image_url"] = (d or {}).get("image_url") or gamesearch.art_for(i["launcher"], i["launch_ref"])
        i["title"] = (d or {}).get("name") or i["title"]
        i["esrb"] = (d or {}).get("esrb") or i["esrb"]
        i["description"] = (d or {}).get("description", "")
        i["adult"] = bool((d or {}).get("adult"))
        i["ref"] = f"{i['launcher']}:{i['launch_ref']}"
    return [i for i in ideas if not i["adult"]]


STORE_LABEL = {"steam": "Steam", "battlenet": "Battle.net", "epic": "Epic Games", "minecraft": "Minecraft Launcher", "gamepass": "PC Game Pass"}


@app.get("/api/device/games/discover")
async def device_game_discover(kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Shelves for "Get more games": what his brothers have that he doesn't, then the ideas list, up to his
    rating cap. Games already approved for him are left out; ones he already asked for say so (asked)."""
    mine = games_for(db, settings, kid.id)
    pending = db.q("SELECT detail, ref FROM requests WHERE kid_id=? AND kind='game' AND state='pending'", (kid.id,))
    asked_refs = {r["ref"].lower() for r in pending if r["ref"]}
    asked_titles = {r["detail"].lower() for r in pending}
    gp = settings.decisions.game_pass_enabled

    def hit(launcher: str, ref: str, title: str, image: str, esrb: str, description: str = "") -> dict:
        r = f"{launcher}:{ref}"
        return {"ref": r, "name": title, "image_url": image, "esrb": esrb, "description": description,
                "store": STORE_LABEL.get(launcher, ""), "asked": r.lower() in asked_refs or title.lower() in asked_titles,
                "points": points_offer(db, kid.id, r)}

    shelves = []
    # The family's own catalogue first: approved for a brother, not for him. A parent already said yes once.
    sibs = [k for k in settings.kids if k.id != kid.id]
    if sibs and family_settings(db)["see"]:
        rows = db.q(f"""SELECT DISTINCT g.* FROM games g JOIN approvals a ON a.game_id=g.id
                        WHERE a.kid_id IN ({",".join("?" * len(sibs))}) ORDER BY g.title""", tuple(k.id for k in sibs))
        fam = [hit(g["launcher"], g["launch_ref"], g["title"], with_art(g)["image_url"], g["rating"]) for g in rows
               if not his_copy(mine, [f"{g['launcher']}:{g['launch_ref']}"], g["title"]) and g["launcher"] in STORE_LABEL
               and (gp or g["launcher"] != "gamepass")]
        if fam:
            shelves.append({"title": f"{sibs[0].name} has these" if len(sibs) == 1 else "Your family has these", "games": fam[:12]})
    cap = ideas_cap(db, kid.id)
    if cap != "off":
        seen = {(s["ref"].lower()) for sh in shelves for s in sh["games"]}
        by_shelf: dict[str, list[dict]] = {}
        for i in await ideas_with_details(db):
            if his_copy(mine, [i["ref"]], i["title"]) or i["ref"].lower() in seen or not discover.rating_ok(i["esrb"], cap):
                continue
            by_shelf.setdefault(i["shelf"], []).append(hit(i["launcher"], i["launch_ref"], i["title"], i["image_url"], i["esrb"], i["description"]))
        shelves += [{"title": t, "games": g} for t, g in by_shelf.items() if g]
    return {"cap": cap, "shelves": shelves}


@app.get("/api/parent/games/ideas")
async def parent_game_ideas(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """The ideas list for the dashboard: each game with whether it's in the catalogue and who it's approved for,
    plus each kid's rating cap (which ideas his screen shows)."""
    cat = {(g["launcher"], g["launch_ref"].lower()): g["id"] for g in db.q("SELECT id, launcher, launch_ref FROM games")}
    appr = db.q("SELECT kid_id, game_id FROM approvals")
    out = []
    for i in await ideas_with_details(db):
        gid = cat.get((i["launcher"], i["launch_ref"].lower()))
        i["game_id"] = gid
        i["approved_for"] = [a["kid_id"] for a in appr if a["game_id"] == gid] if gid else []
        i["store"] = STORE_LABEL.get(i["launcher"], "")
        out.append(i)
    return {"caps": {k.id: ideas_cap(db, k.id) for k in settings.kids}, "choices": discover.CAPS, "ideas": out}


class IdeasCap(BaseModel):
    rating: Literal["off", "E", "E10+", "T", "M"]


@app.put("/api/parent/kids/{kid_id}/ideas")
def parent_set_ideas_cap(kid_id: str, body: IdeasCap, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid_or_404(settings, kid_id)
    db.x("INSERT INTO kv(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", (f"ideas_rating:{kid_id}", body.rating))
    return {"rating": body.rating}


@app.post("/api/parent/games", status_code=201)
async def parent_add_game(g: Game, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    for k in g.approved_for:
        kid_or_404(settings, k)
    gid = await add_game(db, g)
    for k in g.approved_for:
        approve(db, k, gid)
    return {"id": gid}


async def add_game(db: DB, g: Game) -> int:
    """Insert a catalogue game (or return the existing one for the same launcher and reference)."""
    g.launch_ref = g.launch_ref.strip()
    if g.launcher == "steam":
        g.launch_ref = g.launch_ref.rstrip("/").split("/app/")[-1].split("/")[0]  # accept a pasted store link
        if not g.launch_ref.isdigit():
            raise HTTPException(400, "Steam games need the app id (the number in the store link)")
    if g.launcher == "battlenet" and g.launch_ref.lower() in gamesearch.BATTLENET_BY_CODE:
        b = gamesearch.BATTLENET_BY_CODE[g.launch_ref.lower()]   # known product code: canonical case, title and rating
        g.launch_ref, g.title, g.rating = b["code"], g.title.strip() or b["title"], g.rating or b["esrb"]
    if g.launcher == "epic":
        if not gamesearch.EPIC_APP_RE.match(g.launch_ref):
            raise HTTPException(400, "Epic games need the app name the Epic launcher uses (letters and digits, like Fortnite)")
        known = gamesearch.EPIC_BY_APP.get(g.launch_ref.lower())
        if known:   # a known game: canonical case, title and rating
            g.launch_ref, g.title, g.rating = known["app"], g.title.strip() or known["title"], g.rating or known["esrb"]
    if g.launcher == "minecraft":
        known = gamesearch.MINECRAFT_BY_EDITION.get(g.launch_ref.lower())
        if not known:
            raise HTTPException(400, "Minecraft games are \"java\" (Minecraft: Java Edition) or \"bedrock\" (Minecraft for Windows)")
        g.launch_ref, g.title, g.rating = known["edition"], g.title.strip() or known["title"], g.rating or known["esrb"]
    existing = db.one("SELECT id FROM games WHERE launcher=? AND launch_ref=?", (g.launcher, g.launch_ref))
    if existing:
        return existing["id"]
    if g.launcher == "steam":
        if not g.title.strip() or not g.image_url or g.together is None:
            info = await steam_lookup(g.launch_ref)
            g.title = g.title.strip() or info.get("name", "")
            g.image_url = g.image_url or info.get("header_image", "")
            g.together = info.get("together", "") if g.together is None else g.together
    if not g.title.strip():
        raise HTTPException(400, "Give the game a title")
    return db.x("INSERT INTO games(title,launcher,launch_ref,rating,image_url,together) VALUES(?,?,?,?,?,?)",
                (g.title.strip(), g.launcher, g.launch_ref, g.rating, g.image_url, g.together or ""))


async def add_game_from_ref(db: DB, settings: Settings, ref: str) -> int:
    """Add a game picked from search, by "steam:620", "battlenet:WoW", "epic:Fortnite", "minecraft:java" or "gamepass:9NBLGGH4R315"."""
    launcher, _, code = ref.partition(":")
    if launcher == "minecraft":
        if code.lower() not in gamesearch.MINECRAFT_BY_EDITION:
            raise HTTPException(400, "That isn't a Minecraft edition the hub knows")
        return await add_game(db, Game(launcher="minecraft", launch_ref=code))
    if launcher == "steam":
        return await add_game(db, Game(launcher="steam", launch_ref=code))
    if launcher == "battlenet":
        if code.lower() not in gamesearch.BATTLENET_BY_CODE:
            raise HTTPException(400, "That isn't a Battle.net game the hub knows")
        return await add_game(db, Game(launcher="battlenet", launch_ref=code))
    if launcher == "epic":
        if code.lower() in gamesearch.EPIC_BY_APP:
            return await add_game(db, Game(launcher="epic", launch_ref=code))
        hit = next((g for g in epic_library(db, [k.id for k in settings.kids]) if g["app"].lower() == code.lower()), None)
        if not hit:
            raise HTTPException(400, "That isn't an Epic game the hub knows. It shows up once it's on a kid's Epic account.")
        return await add_game(db, Game(launcher="epic", launch_ref=hit["app"], title=hit["title"], image_url=hit.get("image_url", "")))
    if not settings.decisions.game_pass_enabled:
        raise HTTPException(400, "Game Pass is switched off on the hub (decisions.game_pass_enabled)")
    hit = next((x for x in await gamesearch.gamepass_catalogue(db) or [] if x["id"] == code), None)
    if not hit:
        raise HTTPException(400, "That game isn't in PC Game Pass")
    return await add_game(db, Game(launcher="gamepass", launch_ref=code, title=hit["title"], rating=hit["esrb"], image_url=hit["image_url"]))


@app.get("/api/parent/games/search")
async def parent_game_search(q: str, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Every store at once: one row per game with art, rating and the platforms it's on.
    Each platform says which launcher and reference to add, so nobody needs to know an id. Best effort."""
    q = q.strip()[:100]
    if len(q) < 2:
        return {"results": [], "xbox": "skipped"}
    steam, xbox_cat = await asyncio.gather(steam_search(q, db, kid_safe=False), gamesearch.gamepass_catalogue(db))
    in_cat = {(g["launcher"], g["launch_ref"]): g["id"] for g in db.q("SELECT id, launcher, launch_ref FROM games")}
    results = gamesearch.merge(q, steam, gamesearch.battlenet_search(q), gamesearch.xbox_search(q, xbox_cat or []),
                               settings.decisions.game_pass_enabled, in_cat,
                               gamesearch.epic_search(q, epic_library(db, [k.id for k in settings.kids])),
                               gamesearch.minecraft_search(q))
    return {"results": results, "xbox": "ok" if xbox_cat is not None else "unavailable"}


class FromSearch(BaseModel):
    ref: str = Field(pattern=r"^(steam|battlenet|gamepass|epic|minecraft):[A-Za-z0-9_-]{1,64}$")   # a platform's launcher:launch_ref
    approved_for: list[str] = Field(default_factory=list)


@app.post("/api/parent/games/from-search", status_code=201)
async def parent_add_from_search(body: FromSearch, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Add a search result to the catalogue and approve it for the chosen kids in one step."""
    for k in body.approved_for:
        kid_or_404(settings, k)
    gid = await add_game_from_ref(db, settings, body.ref)
    for k in body.approved_for:
        approve(db, k, gid)
    return {"id": gid}


@app.get("/api/parent/steam/search")
async def parent_steam_search(q: str, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    """Steam store matches for a game name, so a kid's request can be approved in one step. Best effort."""
    return await steam_search(q, db, kid_safe=False)


@app.get("/api/parent/steam/app/{appid}")
async def parent_steam_app(appid: str, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    if not appid.isdigit():
        raise HTTPException(400)
    return await steam_app(appid, db)


class Approval(BaseModel):
    approved: bool


@app.put("/api/parent/games/{gid}/kids/{kid_id}")
def parent_set_approval(gid: int, kid_id: str, a: Approval, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid_or_404(settings, kid_id)
    if a.approved:
        approve(db, kid_id, gid)
    else:
        db.x("DELETE FROM approvals WHERE kid_id=? AND game_id=?", (kid_id, gid))
        db.x("DELETE FROM game_installs WHERE kid_id=? AND game_id=?", (kid_id, gid))
    return {}


def approve(db: DB, kid_id: str, gid: int) -> None:
    """Approve a game for a kid and put it on his PC's install list: it installs there by itself."""
    if not db.one("SELECT 1 FROM games WHERE id=?", (gid,)):
        raise HTTPException(404, "no such game")
    db.x("""INSERT INTO approvals(kid_id,game_id,auto_install,approved_at) VALUES(?,?,1,?)
            ON CONFLICT(kid_id,game_id) DO UPDATE SET auto_install=1,
            approved_at=CASE WHEN COALESCE(approved_at,'')='' THEN excluded.approved_at ELSE approved_at END""",
         (kid_id, gid, datetime.now(timezone.utc).isoformat()))
    db.x("""INSERT INTO game_installs(kid_id,game_id,state) VALUES(?,?,'queued') ON CONFLICT(kid_id,game_id)
            DO UPDATE SET state=CASE WHEN state='installed' THEN state ELSE 'queued' END,
            retry=CASE WHEN remove=1 THEN retry+1 ELSE retry END, remove=0""", (kid_id, gid))


@app.patch("/api/parent/games/{gid}")
def parent_edit_game(gid: int, e: GameEdit, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    """Change how a game plays together (the label on its tile: "Play together online" or "Same screen")."""
    if not db.one("SELECT 1 FROM games WHERE id=?", (gid,)):
        raise HTTPException(404, "no such game")
    db.x("UPDATE games SET together=? WHERE id=?", (e.together, gid))
    return {}


@app.delete("/api/parent/games/{gid}")
def parent_delete_game(gid: int, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    db.x("DELETE FROM games WHERE id=?", (gid,))
    return {}


# Buying games: the store's own checkout, the hub around it (see purchases.py) -----------------

def epic_apps(db: DB, kid_id: str) -> set[str]:
    return {g["app"].lower() for g in epic_library(db, [kid_id])}


def sweep_purchases(db: DB) -> list[int]:
    if not db.one("SELECT 1 FROM purchases WHERE state='started' LIMIT 1"):
        return []
    return purchases.sweep(db, lambda k: steamlink.owned(db, k), lambda k: epic_apps(db, k))


PURCHASE_CHECK_SECONDS = 90


async def purchases_forever(db: DB, every: int = PURCHASE_CHECK_SECONDS) -> None:
    """Background: while a parent is buying a Steam game, read that kid's Steam games every minute or two (the usual
    read is every 20 minutes), so the install starts soon after the purchase goes through."""
    while True:
        try:
            for r in db.q("""SELECT DISTINCT p.kid_id FROM purchases p JOIN games g ON g.id=p.game_id
                             WHERE p.state='started' AND g.launcher='steam'"""):
                info = steamlink.owned_info(db, r["kid_id"])
                if time.time() - (info.get("at") or 0) >= every:
                    await steamlink.refresh(db, r["kid_id"], force=True)
            sweep_purchases(db)
        except Exception:
            pass
        await asyncio.sleep(every)


async def buy_guide(db: DB, kid: Kid, game: dict) -> dict:
    """How to buy this game for this kid, with Steam's price and whether he already has it."""
    owned, free, price = None, False, ""
    if game["launcher"] == "steam":
        owns = steamlink.owned(db, kid.id)
        owned = None if owns is None else game["launch_ref"] in owns
        try:
            info = await asyncio.wait_for(steam_app(game["launch_ref"], db), 6)
        except Exception:
            info = {}
        info = info or steam_app_cached(db, game["launch_ref"])
        free, price = bool(info.get("free")), info.get("price", "")
    elif game["launcher"] == "epic":
        owned = True if game["launch_ref"].lower() in epic_apps(db, kid.id) else None
    inst = db.one("SELECT state FROM game_installs WHERE kid_id=? AND game_id=?", (kid.id, game["id"]))
    if inst and inst["state"] == "installed":
        owned = True
    return purchases.guide(game, kid.name, owned=owned, free=free, price=price, steam_account=steamlink.account(db, kid.id))


def purchase_view(db: DB, settings: Settings, p: dict) -> dict:
    g = db.one("SELECT id, title, launcher, launch_ref, image_url FROM games WHERE id=?", (p["game_id"],)) or {}
    kid = settings.kid(p["kid_id"])
    out = {**p, "title": g.get("title", ""), "image_url": with_art(dict(g)).get("image_url", "") if g else "",
           "kid_name": kid.name if kid else p["kid_id"], "words": purchases.describe(p)}
    if p["state"] == "started" and g:
        out["url"] = purchases.store_url(g["launcher"], g["launch_ref"], g["title"])
    return out


@app.get("/api/parent/buy/{kid_id}/{gid}")
async def parent_buy_guide(kid_id: str, gid: int, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """What Buy would show for this game and kid: the store page, the price, the steps. Changes nothing."""
    kid = kid_or_404(settings, kid_id)
    g = db.one("SELECT * FROM games WHERE id=?", (gid,))
    if not g:
        raise HTTPException(404, "no such game")
    open_p = purchases.open_purchase(db, kid.id, gid)
    return {"guide": await buy_guide(db, kid, g), "purchase": purchase_view(db, settings, open_p) if open_p else None}


class BuyIn(BaseModel):
    kid_id: str
    game_id: int | None = None
    ref: str = Field(default="", pattern=r"^((steam|battlenet|gamepass|epic|minecraft):[A-Za-z0-9_-]{1,64})?$")   # a search result instead
    request_id: int | None = None   # the kid's game request this answers: it is approved too
    use_points: bool = True         # the request came with his Skylight points: take them (False = buy it without them)


@app.post("/api/parent/purchases", status_code=201)
async def parent_buy(body: BuyIn, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Buy: approve the game for him (so it installs as soon as it's on his account) and open a purchase the hub
    watches. Returns the store page and the steps. The paying happens on the store's own site; the hub never sees it."""
    kid = kid_or_404(settings, body.kid_id)
    req = None
    if body.request_id is not None:
        req = db.one("SELECT * FROM requests WHERE id=?", (body.request_id,))
        if not req or req["kind"] != "game" or req["kid_id"] != kid.id:
            raise HTTPException(404, "no such game request for him")
        if req["state"] != "pending":
            raise HTTPException(409, f"already {req['state']}")
    gid = body.game_id
    if gid is None and body.ref:
        gid = await add_game_from_ref(db, settings, body.ref)
    if gid is None:
        raise HTTPException(422, "pick the game to buy")
    g = db.one("SELECT * FROM games WHERE id=?", (gid,))
    if not g:
        raise HTTPException(404, "no such game")
    guide = await buy_guide(db, kid, g)
    if guide["kind"] == "none":
        raise HTTPException(400, guide["steps"][0])
    paying = guide["kind"] in ("buy", "subscription")
    # He offered Skylight points for it: they come off in Skylight now, before anything else changes, so a Skylight
    # that doesn't answer leaves everything as it was. Free, owned or Game Pass games take nothing.
    taken, member, balance = 0, "", None
    if req and req["points"] and body.use_points and paying and not purchases.open_purchase(db, kid.id, gid):
        cfg = skylight.load(db)
        member = cfg["members"].get(kid.id, "")
        if not skylight.linked(cfg) or not member:
            raise HTTPException(400, f"Skylight isn't linked for {kid.name}, so his points can't be taken. Buy it without points, or link Skylight in Settings.")
        try:
            bal = (await skylight.balances(db, fresh=True)).get(member)
        except skylight.SkylightError:
            bal = None
        if bal is None:
            raise HTTPException(400, "Can't read his points in Skylight right now. Nothing was changed; try again in a minute.")
        have = bal - skylight.held(db, kid.id, but=req["id"])
        if have < req["points"]:
            raise HTTPException(409, f"{kid.name} has {max(have, 0)} points now, not the {req['points']} this costs. Buy it without points, or decline.")
        try:
            await skylight.add_points(db, member, -req["points"])
        except skylight.SkylightError as e:
            raise HTTPException(400, f"Couldn't take his points in Skylight ({e}). Nothing was changed.")
        taken, balance = req["points"], bal - req["points"]
    approve(db, kid.id, gid)
    p = None
    if paying:
        p = purchases.start(db, kid.id, gid, g["launcher"], guide["price"], parent, body.request_id)
        if taken:
            db.x("UPDATE purchases SET points=?, points_member=? WHERE id=?", (taken, member, p["id"]))
            db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES(?,?,?,?)",
                 (kid.id, "points_spent", f"Paid {taken} Skylight points for {g['title']}" + (f" ({guide['price']})" if guide["price"] else ""),
                  datetime.now().isoformat(timespec="seconds")))
    if req:
        db.x("UPDATE requests SET state='approved', decided_by=?, decided_at=datetime('now') WHERE id=?", (parent, req["id"]))
        later = (f" {parent} is getting it for you now. It installs on your PC by itself as soon as it arrives."
                 if p else " It's installing on your PC now. Look for it on your home screen.")
        spent = (f" You paid {taken} points" + (f" and have {balance} left." if balance is not None else ".") if taken
                 else f" Your {req['points']} points weren't used." if req["points"] else "")
        db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,?,?,?)",
             (kid.id, "message", f"Yes! {g['title']} is approved.{spent}{later}"[:300], parent))
    sweep_purchases(db)   # already there (Steam had it after all)? Then it closes now.
    if p:
        p = db.one("SELECT * FROM purchases WHERE id=?", (p["id"],))
    return {"game_id": gid, "guide": guide, "purchase": purchase_view(db, settings, p) if p else None}


@app.get("/api/parent/purchases")
def parent_purchases(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Games being bought (waiting to arrive) and the ones bought in the last 90 days, newest first."""
    sweep_purchases(db)
    rows = db.q("""SELECT * FROM purchases WHERE state='started' OR started_at >= ? ORDER BY id DESC LIMIT 100""",
                ((datetime.now(timezone.utc) - timedelta(days=90)).isoformat(timespec="seconds"),))
    views = [purchase_view(db, settings, p) for p in rows]
    return {"open": [v for v in views if v["state"] == "started"], "done": [v for v in views if v["state"] != "started"]}


@app.post("/api/parent/purchases/{pid}/bought")
def parent_purchase_bought(pid: int, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """I bought it: for stores the hub can't look into (Battle.net), or to start the install without waiting."""
    if not purchases.close(db, pid, "parent", parent):
        raise HTTPException(409, "that purchase isn't open")
    return purchase_view(db, settings, db.one("SELECT * FROM purchases WHERE id=?", (pid,)))


@app.post("/api/parent/purchases/{pid}/cancel")
async def parent_purchase_cancel(pid: int, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Didn't buy it after all. The game stays approved; unapprove it in Games to take it off his list.
    Skylight points he paid for it go back first; if Skylight doesn't answer, the purchase stays open."""
    p = db.one("SELECT * FROM purchases WHERE id=?", (pid,))
    if not p or p["state"] != "started":
        raise HTTPException(409, "that purchase isn't open")
    if p["points"] and not p["points_back"] and p["points_member"]:
        try:
            await skylight.add_points(db, p["points_member"], p["points"])
        except skylight.SkylightError as e:
            raise HTTPException(400, f"Couldn't give his {p['points']} points back in Skylight ({e}). The purchase is still open; try again.")
        db.x("UPDATE purchases SET points_back=1 WHERE id=?", (pid,))
        g = db.one("SELECT title FROM games WHERE id=?", (p["game_id"],)) or {"title": "a game"}
        now = datetime.now().isoformat(timespec="seconds")
        db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES(?,?,?,?)",
             (p["kid_id"], "points_returned", f"{parent} didn't buy {g['title']}; {p['points']} Skylight points went back", now))
        db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,?,?,?)",
             (p["kid_id"], "message", f"{g['title']} wasn't bought after all, so your {p['points']} points are back.", parent))
    if not purchases.cancel(db, pid):
        raise HTTPException(409, "that purchase isn't open")
    return purchase_view(db, settings, db.one("SELECT * FROM purchases WHERE id=?", (pid,)))


# Sites ----------------------------------------------------------------------

class Site(BaseModel):
    domain: str = Field(min_length=3, max_length=200)


@app.get("/api/parent/sites")
def parent_sites(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    return {"mode": settings.decisions.web_mode, "sites": allowed_sites(db, settings)}


@app.post("/api/parent/sites")
def parent_add_site(s: Site, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    open_site(db, s.domain.lower().strip(), parent)
    return {}


@app.delete("/api/parent/sites/{domain:path}")   # a site can carry a path, e.g. epicgames.com/id
def parent_del_site(domain: str, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    db.x("DELETE FROM sites WHERE domain=?", (domain.lower(),))
    return {}


# Voice invites --------------------------------------------------------------

# History: how long it is kept, and clearing it --------------------------------

@app.get("/api/parent/retention")
def parent_retention(parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    days = retention.get(db)
    return {"days": days, "choices": list(retention.CHOICES),
            "kinds": [{"kind": k, "label": label, "days": days[k]} for k, (label, _) in retention.KINDS.items()]}


class RetentionIn(BaseModel):
    days: dict[str, int]


@app.put("/api/parent/retention")
def parent_set_retention(r: RetentionIn, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    bad = [k for k, v in r.days.items() if k not in retention.KINDS or v not in retention.CHOICES]
    if bad:
        raise HTTPException(422, f"unknown kind or number of days: {', '.join(bad)}")
    days = retention.put(db, r.days)
    retention.prune(db, rules.local_now(settings.timezone))   # a shorter window takes effect now, not in an hour
    return {"days": days}


@app.delete("/api/parent/history/{kind}")
def parent_clear_history(kind: str, kid_id: str | None = None, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    if kind not in retention.KINDS:
        raise HTTPException(404)
    if kid_id:
        kid_or_404(settings, kid_id)
    return {"deleted": retention.clear(db, kind, kid_id=kid_id)}


@app.post("/api/parent/start-fresh")
def parent_start_fresh(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Empty the chats and history of every kid, after a backup next to the database. Settings and accounts stay."""
    now = rules.local_now(settings.timezone)
    folder = Path(os.environ.get("HUB_DB", "hub.db")).resolve().parent
    try:
        kept = retention.backup(db, folder)
    except Exception as e:   # no backup, no deleting
        raise HTTPException(507, f"The backup didn't work, so nothing was deleted ({e}).")
    return {"deleted": retention.start_fresh(db, rules.day_key(now)), "backup": kept.name}


class InviteIn(BaseModel):
    kid_id: str = ""
    kid_ids: list[str] = Field(default=[], max_length=20)   # a friend of more than one kid still gets one link
    friend_name: str = Field(min_length=1, max_length=60)


class InviteKids(BaseModel):
    kid_ids: list[str] = Field(min_length=1, max_length=20)


def _kick(settings: Settings, identity: str, rooms: list[str]) -> None:
    """Take someone out of the voice rooms they may be in right now. Best effort: LiveKit may be down."""
    for room in rooms:
        try:
            httpx.post(f"{settings.livekit.api_url}/twirp/livekit.RoomService/RemoveParticipant", json={"room": room, "identity": identity},
                       headers={"Authorization": f"Bearer {livekit_admin_token(settings, room)}"}, timeout=5)
        except httpx.HTTPError:
            pass


@app.get("/api/parent/invites")
def parent_invites(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    rows = db.q("SELECT * FROM invites WHERE kind='friend' ORDER BY created_at DESC")   # family members: /api/parent/relatives
    for r in rows:
        link = friends.link_of(db, r["person"])
        r["link"] = f"{settings.livekit.public_join_base}/join/{link}" if link else ""
    return rows


@app.post("/api/parent/invites", status_code=201)
def parent_create_invite(i: InviteIn, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    kid_ids = list(dict.fromkeys(i.kid_ids or [i.kid_id]))
    for k in kid_ids:
        kid_or_404(settings, k)
    code = friends.add(db, i.friend_name.strip(), kid_ids)
    return {"code": code, "link": f"{settings.livekit.public_join_base}/join/{code}"}


@app.delete("/api/parent/invites/{code}")
def parent_revoke_invite(code: str, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    inv = db.one("SELECT * FROM invites WHERE code=?", (code,))
    if not inv:
        raise HTTPException(404)
    friends.revoke(db, inv["person"])
    _kick(settings, friends.identity(inv["person"]), calls.rooms(settings))
    return {}


@app.put("/api/parent/invites/{code}/kids")
def parent_invite_kids(code: str, body: InviteKids, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Which kids a friend may talk to. Their link stays the same."""
    inv = db.one("SELECT * FROM invites WHERE code=? AND kind='friend'", (code,))
    if not inv or not friends.of_person(db, inv["person"]):
        raise HTTPException(404)
    for k in body.kid_ids:
        kid_or_404(settings, k)
    gone = friends.set_kids(db, inv["person"], list(dict.fromkeys(body.kid_ids)))
    _kick(settings, friends.identity(inv["person"]), list({r for k in gone for r in (calls.kid_room(k), calls.room_of_kid(k)) if r}))
    return {"kid_ids": [i["kid_id"] for i in friends.of_person(db, inv["person"])]}


# --------------------------------------------------------------------------- friend join

@app.get("/join/{code}", response_class=HTMLResponse)
def join_page(code: str, db: DB = Depends(get_db)):
    friends.of_link(db, code)
    # The page's Home Screen file belongs to this link, so the icon a friend adds opens this same page.
    return HTMLResponse((STATIC / "join.html").read_text(encoding="utf-8").replace("LINK_CODE", code))


@app.post("/api/voice/join/{code}")
def voice_join(code: str, kid: str = "", db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """The friend's token for one kid's room (`kid`; without it, the first kid they are friends with)."""
    inv = next((i for i in friends.of_link(db, code) if not kid or i["kid_id"] == kid), None)
    if not inv:
        raise HTTPException(404, "You can't call that person.")
    if settings.decisions.friend_verification == "discord_oauth" and not inv["verified_by"]:
        # TODO(discord_oauth): redirect the friend's parent through Discord OAuth, store their
        # Discord user id in invites.verified_by, then allow joining. Not built yet.
        raise HTTPException(403, "A parent needs to confirm this invite first.")
    if (inv.get("kind") or "friend") == "relative":
        raise HTTPException(403, "Calls aren't on for family member links yet. Messages work below.")
    who = kid_or_404(settings, inv["kid_id"])
    room = calls.friend_room(db, settings, inv["person"], who)
    db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES(?,?,?,?)",
         (who.id, "friend_joined_voice", inv["friend_name"], rules.local_now(settings.timezone).isoformat(timespec="seconds")))
    # Identity is tied to the invite, so revoking it lets the hub kick that friend (see voice/README).
    return {"url": settings.livekit.url, "room": room, "kid_name": who.name, "friend_name": inv["friend_name"],
            "token": livekit_token(settings, friends.identity(inv["person"]), inv["friend_name"], room, ttl=3 * 3600)}



# New-PC setup: one line a parent pastes into PowerShell on a fresh Windows PC ---------------------
#   irm http://<hub>/setup/<code> | iex
# The code names the kid; the script it returns claims the PC's tokens, downloads the newest build
# from this hub and runs the installer. Codes expire, so a code seen over someone's shoulder goes stale.

SETUP_CODE_HOURS = 12
SETUP_ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"   # no 0/O or 1/I, it gets read off a phone
SETUP_SCRIPT = Path(__file__).parent / "setup_pc.ps1"


def setup_code_row(db: DB, code: str) -> dict | None:
    r = db.one("SELECT * FROM setup_codes WHERE code=?", (code.strip().upper(),))
    return r if r and r["expires_at"] > time.time() else None


def hub_base(request: Request) -> str:
    return str(request.base_url).rstrip("/")


@app.post("/api/parent/kids/{kid_id}/setup-code", status_code=201)
def parent_setup_code(kid_id: str, request: Request, parent: str = Depends(current_parent), db: DB = Depends(get_db),
                      settings: Settings = Depends(get_settings)):
    kid = kid_or_404(settings, kid_id)
    code = "".join(secrets.choice(SETUP_ALPHABET) for _ in range(8))
    expires = time.time() + SETUP_CODE_HOURS * 3600
    db.x("INSERT INTO setup_codes(code,kid_id,created_by,expires_at) VALUES(?,?,?,?)", (code, kid.id, parent, expires))
    have = {a: updates.current(app.state.updates_dir, a) is not None for a in updates.ARCHES}
    return {"code": code, "kid_id": kid.id, "command": f"irm {hub_base(request)}/setup/{code} | iex",
            "expires_at": datetime.fromtimestamp(expires).astimezone().isoformat(timespec="minutes"),
            "builds": have}


@app.get("/setup/{code}")
def setup_script(code: str, request: Request, db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """The bootstrap script. Holds no secret itself: it trades the code for the tokens when it runs."""
    row = setup_code_row(db, code)
    if not row or not settings.kid(row["kid_id"]):
        body = ('Write-Host "This setup code is not valid any more. Make a new one on the dashboard: '
                'the kid\'s card, Set up a new PC." -ForegroundColor Red\n')
        return Response(body, media_type="text/plain; charset=utf-8", status_code=200)
    kid = settings.kid(row["kid_id"])
    script = (SETUP_SCRIPT.read_text(encoding="utf-8")
              .replace("__HUB__", hub_base(request)).replace("__CODE__", row["code"]).replace("__KIDNAME__", kid.name))
    return Response(script, media_type="text/plain; charset=utf-8")


class SetupClaimIn(BaseModel):
    computer: str = Field(default="", max_length=64)
    arch: Literal["x64", "arm64"] = "x64"


@app.post("/api/setup/{code}/claim")
def setup_claim(code: str, body: SetupClaimIn, db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    row = setup_code_row(db, code)
    kid = settings.kid(row["kid_id"]) if row else None
    if not kid:
        raise HTTPException(404, "setup code not valid any more")
    build = updates.current(app.state.updates_dir, body.arch)
    if not build:
        raise HTTPException(409, f"the hub has no {body.arch} PC build yet; turn on updates in config.yaml")
    now = rules.local_now(settings.timezone).isoformat(timespec="seconds")
    db.x("UPDATE setup_codes SET used_at=?, used_by=? WHERE code=?", (now, body.computer, row["code"]))
    db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES(?,?,?,?)", (kid.id, "pc_setup", f"setup started on {body.computer or 'a PC'}", now))
    return {"kid_id": kid.id, "kid_name": kid.name, "windows_user": kid.id, "device_token": kid.device_token,
            "extension_token": kid.extension_token, "web_mode": settings.decisions.web_mode, "build": build}


# --------------------------------------------------------------------------- dashboard

@app.get("/", response_class=HTMLResponse)
def dashboard():
    return FileResponse(STATIC / "index.html")


@app.get("/healthz")
def healthz(db: DB = Depends(get_db)):
    """The self-updater's health check (deploy/hub-autoupdate.sh): up, database readable, which version."""
    db.one("SELECT COUNT(*) AS n FROM sqlite_master")
    return {"ok": True, "version": hub_version()}


# Skylight points ------------------------------------------------------------

def _skylight_error(e: skylight.SkylightError):
    raise HTTPException(400, str(e))


@app.post("/api/device/points/buy")
async def device_buy_time(kid: Kid = Depends(current_device), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """He spends Skylight points on extra minutes: the points come off in Skylight first, then the minutes go on.
    Straight away, no parent needed (Patrick's choice), up to the daily cap a parent set."""
    cfg = skylight.load(db)
    member = cfg["members"].get(kid.id)
    if not skylight.linked(cfg) or not member:
        raise HTTPException(400, "Points aren't set up. Ask Mom or Dad.")
    try:
        await skylight.balances(db, fresh=True)
    except skylight.SkylightError:
        pass
    now = rules.local_now(settings.timezone)
    st = today_state(db, settings, kid, now)
    o = skylight.offer(db, kid.id, rules.day_key(now), st.lock_reason, st.minutes_to_stop)
    if o is None:
        raise HTTPException(400, "Can't reach Skylight right now. Try again in a minute.")
    if not o["can_buy"]:
        raise HTTPException(400, o["why"])
    try:
        await skylight.add_points(db, member, -o["price_points"])
    except skylight.SkylightError:
        raise HTTPException(400, "Can't reach Skylight right now. Your points weren't used.")
    db.x("INSERT INTO grants(kid_id,day,minutes,by,until,points) VALUES(?,?,?,?,'',?)",
         (kid.id, rules.day_key(now), o["price_minutes"], skylight.BY, o["price_points"]))
    db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES(?,?,?,?)",
         (kid.id, "points_spent", f"Bought {o['price_minutes']} min with {o['price_points']} Skylight points", now.isoformat()))
    return {"minutes": o["price_minutes"], "points": o["price_points"], "balance": o["balance"] - o["price_points"]}


@app.get("/api/parent/skylight")
async def parent_skylight(parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Skylight link status, the household's people (to match to the kids), balances, price and cap."""
    cfg = skylight.load(db)
    out = {k: cfg[k] for k in ("price_points", "price_minutes", "daily_cap", "members", "games_on", "game_points", "game_dollars")}
    out.update(linked=skylight.linked(cfg), frame_id=cfg.get("frame_id", ""), frames=[], people=[], balances={}, error="")
    if not out["linked"]:
        return out
    try:
        out["frames"] = await skylight.frames(db)
        if not out["frame_id"] and out["frames"]:
            cfg["frame_id"] = out["frame_id"] = out["frames"][0]["id"]
            skylight.save(db, cfg)
        if out["frame_id"]:
            out["people"] = await skylight.people(db, out["frame_id"])
            if not cfg["members"]:   # first time: match by name
                for k in settings.kids:
                    hit = next((p for p in out["people"] if p["name"].strip().lower().startswith(k.name.lower())), None)
                    if hit:
                        cfg["members"][k.id] = hit["id"]
                skylight.save(db, cfg)
                out["members"] = cfg["members"]
            out["balances"] = await skylight.balances(db, fresh=True)
            out["error"] = skylight._balances["error"]
    except skylight.SkylightError as e:
        out["error"] = str(e)
    now = rules.local_now(settings.timezone)
    out["bought_today"] = {k.id: skylight.bought_today(db, k.id, rules.day_key(now)) for k in settings.kids}
    out["purchases"] = {k.id: skylight.purchases(db, k.id, rules.day_key(now)) for k in settings.kids}
    out["held"] = {k.id: skylight.held(db, k.id) for k in settings.kids}   # points offered for games waiting on a parent
    return out


class SkylightGiveBack(BaseModel):
    kid_id: str = Field(min_length=1, max_length=40)
    grant_id: int | None = None      # which purchase; default his newest one today


@app.post("/api/parent/skylight/giveback")
async def parent_skylight_giveback(body: SkylightGiveBack, parent: str = Depends(current_parent), db: DB = Depends(get_db),
                                   settings: Settings = Depends(get_settings)):
    """Undo a purchase: the points go back in Skylight first, then the bought minutes come off his day."""
    kid = kid_or_404(settings, body.kid_id)
    cfg = skylight.load(db)
    member = cfg["members"].get(kid.id)
    if not skylight.linked(cfg) or not member:
        raise HTTPException(400, f"Skylight isn't linked for {kid.name}.")
    day = rules.day_key(rules.local_now(settings.timezone))
    bought = skylight.purchases(db, kid.id, day)
    g = next((b for b in bought if body.grant_id in (None, b["id"])), None)
    if not g:
        raise HTTPException(404, f"{kid.name} hasn't bought any time with points today.")
    points = g["points"] or cfg["price_points"]   # purchases from before points were recorded paid the price of the day
    try:
        await skylight.add_points(db, member, points)
    except skylight.SkylightError as e:
        raise HTTPException(400, f"{e} Nothing was changed.")
    db.x("DELETE FROM grants WHERE id=?", (g["id"],))
    now = rules.local_now(settings.timezone)
    db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES(?,?,?,?)",
         (kid.id, "points_returned", f"{parent} gave back {points} Skylight points and took off {g['minutes']} min", now.isoformat()))
    try:
        bal = (await skylight.balances(db, fresh=True)).get(member)
    except skylight.SkylightError:
        bal = None
    return {"points": points, "minutes": g["minutes"], "balance": bal}


class SkylightSignIn(BaseModel):
    email: str = Field(min_length=3, max_length=200)
    password: str = Field(min_length=1, max_length=200)


def _store_tokens(db: DB, tokens: dict) -> None:
    cfg = skylight.load(db)
    cfg.update(tokens)
    skylight.save(db, cfg)


@app.post("/api/parent/skylight/signin")
async def parent_skylight_signin(body: SkylightSignIn, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    """The email and password go to Skylight and nowhere else; the hub keeps only Skylight's tokens."""
    try:
        r = await skylight.sign_in(body.email.strip(), body.password)
    except skylight.SkylightError as e:
        _skylight_error(e)
    if "tokens" in r:
        _store_tokens(db, r["tokens"])
        return {"linked": True}
    return {"code_needed": r["code_needed"]}


class SkylightCode(BaseModel):
    id: str = Field(max_length=64)
    code: str = Field(max_length=20)


@app.post("/api/parent/skylight/code")
async def parent_skylight_code(body: SkylightCode, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    try:
        r = await skylight.submit_code(body.id, body.code)
    except skylight.SkylightError as e:
        _skylight_error(e)
    _store_tokens(db, r["tokens"])
    return {"linked": True}


class SkylightSettings(BaseModel):
    frame_id: str | None = Field(default=None, max_length=40)
    members: dict[str, str] | None = None
    price_points: int | None = Field(default=None, ge=1, le=100000)
    price_minutes: int | None = Field(default=None, ge=5, le=120)
    daily_cap: int | None = Field(default=None, ge=0, le=240)
    games_on: bool | None = None                                        # kids may pay for games with points
    game_points: int | None = Field(default=None, ge=1, le=100000)      # this many points...
    game_dollars: int | None = Field(default=None, ge=1, le=1000)       # ...pay for this many dollars of a game


@app.put("/api/parent/skylight")
def parent_skylight_settings(body: SkylightSettings, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    cfg = skylight.load(db)
    if body.members is not None:
        for k in body.members:
            kid_or_404(settings, k)
        cfg["members"] = {k: v for k, v in body.members.items() if v}
    for f in ("frame_id", "price_points", "price_minutes", "daily_cap", "games_on", "game_points", "game_dollars"):
        if getattr(body, f) is not None:
            cfg[f] = getattr(body, f)
    skylight.save(db, cfg)
    return {k: cfg[k] for k in ("price_points", "price_minutes", "daily_cap", "members", "games_on", "game_points", "game_dollars")}


@app.delete("/api/parent/skylight")
def parent_skylight_unlink(parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    cfg = skylight.load(db)
    for k in ("access_token", "refresh_token", "expires_at"):
        cfg.pop(k, None)
    skylight.save(db, cfg)
    return {}


# Sign-in codes: the kids' account emails (mailcodes.py) ------------------------------------

def mail_view(db: DB, settings: Settings, cfg: dict) -> dict:
    kids = [(k.id, k.name) for k in settings.kids]
    return {"linked": mailcodes.linked(cfg), "user": cfg["user"], "host": cfg["host"], "folder": cfg["folder"],
            "error": cfg["error"], "checked_at": cfg["checked_at"],
            "kids": [{"id": i, "name": n, "addresses": cfg["kids"].get(i, [])} for i, n in kids],
            "suggested": mailcodes.suggest_addresses(cfg["user"], kids) if cfg["user"] else {},
            "gmail": gmailapi.view(gmailapi.load(db))}


@app.get("/api/parent/mail")
async def parent_mail(kid_id: str | None = None, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """The mailbox link, each kid's addresses, and the latest emails to them (newest first)."""
    if kid_id:
        kid_or_404(settings, kid_id)
    cfg = await mailcodes.check(db)
    out = mail_view(db, settings, cfg)
    out["messages"] = mailcodes.recent(db, kid_id, limit=60)
    return out


@app.get("/api/parent/mail/codes")
async def parent_mail_codes(parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    """Codes from the last few minutes that no parent has dismissed: Home shows them on top."""
    cfg = await mailcodes.check(db)
    return {"linked": mailcodes.linked(cfg), "codes": mailcodes.fresh_codes(db), "error": cfg["error"] if mailcodes.linked(cfg) else ""}


class MailLink(BaseModel):
    user: str = Field(min_length=3, max_length=200)
    password: str = Field(min_length=1, max_length=200)
    host: str = Field(default="", max_length=200)
    port: int = Field(default=0, ge=0, le=65535)


@app.post("/api/parent/mail/link")
async def parent_mail_link(body: MailLink, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Check the email and app password with the mail server, then keep them on this box."""
    user = body.user.strip()
    try:
        host = body.host.strip() or mailcodes.server_for(user)
    except mailcodes.MailError as e:
        raise HTTPException(400, str(e))
    cfg = mailcodes.load(db)
    cfg.update(user=user, password=body.password.replace(" ", "") if "gmail" in host else body.password,
               host=host, port=body.port or (1143 if host in ("127.0.0.1", "localhost") else 993),
               last_uid=0, uidvalidity="", error="", checked_at=0)
    try:
        await asyncio.to_thread(mailcodes.test_login, cfg)
    except mailcodes.MailError as e:
        raise HTTPException(400, str(e))
    if not cfg["kids"]:
        cfg["kids"] = mailcodes.suggest_addresses(user, [(k.id, k.name) for k in settings.kids])
    mailcodes.save(db, cfg)
    cfg = await mailcodes.check(db, force=True)
    return mail_view(db, settings, cfg)


class MailSettings(BaseModel):
    kids: dict[str, list[str]] | None = None
    folder: str | None = Field(default=None, max_length=100)


@app.put("/api/parent/mail")
async def parent_mail_settings(body: MailSettings, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    cfg = mailcodes.load(db)
    if body.kids is not None:
        kids = {}
        for kid_id, addrs in body.kids.items():
            kid_or_404(settings, kid_id)
            clean = sorted({a.strip().lower() for a in addrs if a.strip()})
            bad = [a for a in clean if not re.fullmatch(r"[^@\s]+@[^@\s]+\.[^@\s]+", a)]
            if bad:
                raise HTTPException(422, f"That doesn't look like an email address: {bad[0]}")
            kids[kid_id] = clean
        cfg["kids"] = {k: v for k, v in kids.items() if v}
    if body.folder is not None:
        cfg["folder"] = body.folder.strip() or "INBOX"
    cfg.update(last_uid=0, uidvalidity="", checked_at=0)   # look back again for the new addresses (repeats are skipped)
    mailcodes.save(db, cfg)
    cfg = await mailcodes.check(db, force=True)
    return mail_view(db, settings, cfg)


@app.delete("/api/parent/mail")
def parent_mail_unlink(parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    """Forget the app password. Emails already on the hub stay until the retention window (or Clear)."""
    cfg = mailcodes.load(db)
    cfg.update(password="", error="")
    mailcodes.save(db, cfg)
    return {}


# Each kid's own Gmail, signed in with Google (gmailapi.py) ---------------------------------

def _gmail_error(e: gmailapi.GmailError):
    raise HTTPException(400, str(e))


class GmailClient(BaseModel):
    text: str = Field(min_length=10, max_length=4000)   # the client JSON Google gives you, or "id secret"


@app.put("/api/parent/gmail/client")
def parent_gmail_client(body: GmailClient, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    try:
        cid, sec = gmailapi.read_client(body.text)
    except gmailapi.GmailError as e:
        _gmail_error(e)
    cfg = gmailapi.load(db)
    if cfg.get("client_id") and cfg["client_id"] != cid:
        cfg["kids"] = {}          # tokens belong to the old client
    cfg.update(client_id=cid, client_secret=sec)
    gmailapi.save(db, cfg)
    return gmailapi.view(cfg)


@app.post("/api/parent/gmail/{kid_id}/start")
def parent_gmail_start(kid_id: str, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """The Google sign-in address to open. Sign in as the kid, allow read-only Gmail, then paste back the address
    the browser ends on (it starts with http://localhost and won't load: that's expected)."""
    kid_or_404(settings, kid_id)
    hint = next((a for a in mailcodes.load(db)["kids"].get(kid_id, []) if a.endswith("@gmail.com") and "+" not in a), "")
    try:
        return {"url": gmailapi.start(gmailapi.load(db), kid_id, hint)}
    except gmailapi.GmailError as e:
        _gmail_error(e)


class GmailFinish(BaseModel):
    url: str = Field(min_length=10, max_length=4000)


@app.post("/api/parent/gmail/finish")
async def parent_gmail_finish(body: GmailFinish, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    try:
        r = await gmailapi.finish(db, body.url)
    except gmailapi.GmailError as e:
        _gmail_error(e)
    except httpx.HTTPError as e:
        raise HTTPException(502, f"Couldn't reach Google: {e}")
    cfg = await mailcodes.check(db, force=True)
    return {**r, **mail_view(db, settings, cfg)}


@app.delete("/api/parent/gmail/{kid_id}")
async def parent_gmail_unlink(kid_id: str, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Forget the kid's Google sign-in and ask Google to cancel it. His emails already on the hub stay until History clears them."""
    kid_or_404(settings, kid_id)
    await gmailapi.unlink(db, kid_id)
    return gmailapi.view(gmailapi.load(db))



def mail_or_404(db: DB, mid: int) -> dict:
    m = db.one("SELECT * FROM mail WHERE id=?", (mid,))
    if not m:
        raise HTTPException(404, "That email is gone (old emails are cleared after a while).")
    return m


@app.get("/api/parent/mail/{mid}")
def parent_mail_open(mid: int, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    return mail_or_404(db, mid)


@app.post("/api/parent/mail/{mid}/seen")
def parent_mail_seen(mid: int, parent: str = Depends(current_parent), db: DB = Depends(get_db)):
    mail_or_404(db, mid)
    db.x("UPDATE mail SET seen=1 WHERE id=?", (mid,))
    return {}


@app.post("/api/parent/mail/{mid}/show", status_code=201)
def parent_mail_show(mid: int, parent: str = Depends(current_parent), db: DB = Depends(get_db), settings: Settings = Depends(get_settings)):
    """Put the code on the kid's own screen, as a parent message (only when a parent presses the button)."""
    m = mail_or_404(db, mid)
    if not m["code"]:
        raise HTTPException(422, "That email has no code in it.")
    kid = kid_or_404(settings, m["kid_id"])
    text = f"Your {m['service']} code: {m['code']}"
    cid = db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,?,?,?)", (kid.id, "message", text, parent))
    db.x("UPDATE mail SET seen=1 WHERE id=?", (mid,))
    return {"id": cid, "text": text}


from . import portal  # noqa: E402  (the new dashboard pages' endpoints; imports this module)
app.include_router(portal.router)
app.include_router(lockdown.router)
app.include_router(fix.router)
app.include_router(adminask.router)
