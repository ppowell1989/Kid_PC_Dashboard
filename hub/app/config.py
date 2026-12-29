"""Loads config.yaml into typed settings."""
from __future__ import annotations

import os
from functools import lru_cache
from typing import Literal

import yaml
from pydantic import BaseModel, Field


class DayValues(BaseModel):
    weekday: int
    weekend: int


class DayTimes(BaseModel):
    weekday: str
    weekend: str


class Kid(BaseModel):
    id: str
    name: str
    device_token: str            # admin helper only (kept where the kid cannot read it)
    extension_token: str = ""    # Chrome extension only; may post visits and nothing else
    adguard_client: str = ""
    daily_minutes: DayValues = DayValues(weekday=90, weekend=180)
    bedtime: DayTimes = DayTimes(weekday="20:30", weekend="21:30")


class Parent(BaseModel):
    name: str
    password_hash: str


class Decisions(BaseModel):
    web_mode: Literal["allowlist", "filtered"] = "filtered"
    game_pass_enabled: bool = False
    friend_verification: Literal["none", "discord_oauth"] = "none"
    remote_access: Literal["lan_only", "parents", "tailscale", "public"] = "lan_only"   # see remote.py
    # Search in Chrome. google_web: Google's plain "Web" results (no AI Overview) with SafeSearch locked;
    # kiddle: a kids' search engine; google: normal Google with SafeSearch (has AI Overviews).
    search: Literal["google_web", "kiddle", "google"] = "google_web"


class AdGuard(BaseModel):
    enabled: bool = False
    dns_ip: str = ""                     # AdGuard's DNS address on the LAN (e.g. the TrueNAS IP); PCs use it when enabled
    url: str = "http://adguard:3000"
    username: str = "admin"
    password: str = ""
    poll_seconds: int = 120


class LiveKit(BaseModel):
    url: str = "ws://localhost:7880"
    api_url: str = "http://livekit:7880"   # server-side API, used to kick revoked friends
    api_key: str = "devkey"
    api_secret: str = "devsecret-devsecret-devsecret-devsecret"
    public_join_base: str = "http://localhost:8080"


class DiscordOAuth(BaseModel):
    client_id: str = ""
    client_secret: str = ""
    redirect_uri: str = ""


class Updates(BaseModel):
    enabled: bool = False
    github_repo: str = "ppowell1989/Kid_PC_Dashboard"
    release_tag: str = "test-build"
    branch: str = "main"              # the branch the builds are made from
    github_token: str = ""            # fine-grained token, this repo only, Contents: read
    poll_minutes: int = 1             # a merged change should reach the PCs soon after its build finishes


class Consoles(BaseModel):
    # Game consoles a parent links in Settings share each kid's daily time. Nothing happens until
    # an account is linked. False turns the feature off entirely (no Nintendo sign-in, no polling).
    enabled: bool = True
    poll_seconds: int = 180
    # Nintendo turns away old versions of its parent app ("update_required"). The library pretends to be a
    # recent one; when Nintendo moves on before the library does, set the current app version and build here.
    nintendo_app_version: str = ""
    nintendo_app_build: str = ""


class Settings(BaseModel):
    timezone: str = "America/New_York"
    # When his time runs out (or bedtime comes) in the middle of a game, the game keeps going this many more minutes so
    # he can save. 0 turns it off. A parent's pause never waits.
    grace_minutes: int = Field(default=3, ge=0, le=10)
    # If he presses "Finish my game" on the time warning, the game he is in stays open until he leaves it instead, so a
    # match is never cut off. This is the longest that can last after his time ran out. 0 takes the button away.
    finish_minutes: int = Field(default=45, ge=0, le=120)
    parents: list[Parent] = Field(default_factory=list)
    kids: list[Kid] = Field(default_factory=list)
    decisions: Decisions = Decisions()
    lan_cidrs: list[str] = Field(default_factory=lambda: ["192.168.0.0/16", "10.0.0.0/8", "172.16.0.0/12", "127.0.0.0/8"])
    allowed_sites: list[str] = Field(default_factory=list)
    # Apps the helper on each PC installs (silently, as SYSTEM) if they are missing.
    managed_apps: list[Literal["steam", "chrome", "battlenet", "epic", "minecraft", "gamingservices", "xbox"]] = Field(default_factory=lambda: ["steam", "chrome"])
    session_secret: str = "dev-secret"
    adguard: AdGuard = AdGuard()
    # DNS filter the kid PCs use. Until AdGuard runs on the hub, Cloudflare for Families blocks adult
    # and malware sites (it sees the kids' lookups; AdGuard keeps them local). "none" only for testing.
    dns_filter: Literal["cloudflare_family", "adguard", "none"] = "cloudflare_family"
    # Searches containing any of these (case-insensitive) are flagged red on the dashboard. GUESS: edit to taste.
    flag_words: list[str] = [
        "porn", "sex", "nude", "naked", "xxx", "boobs", "hentai", "onlyfans", "nsfw", "rule 34",
        "gore", "suicide", "kill myself", "self harm", "cutting", "drugs", "vape", "weed",
        # Looking for a way around the controls is worth a parent's glance too.
        "bypass", "unblock", "vpn", "proxy", "parental control", "screen time hack", "task manager", "safe mode",
    ]
    livekit: LiveKit = LiveKit()
    discord_oauth: DiscordOAuth = DiscordOAuth()
    updates: Updates = Updates()
    consoles: Consoles = Consoles()

    def kid(self, kid_id: str) -> Kid | None:
        return next((k for k in self.kids if k.id == kid_id), None)

    def kid_by_token(self, token: str) -> Kid | None:
        return next((k for k in self.kids if k.device_token == token), None)

    def kid_by_extension_token(self, token: str) -> Kid | None:
        return next((k for k in self.kids if token and token in (k.extension_token, k.device_token)), None)


def load_settings(path: str | None = None) -> Settings:
    path = path or os.environ.get("HUB_CONFIG", "config.yaml")
    with open(path, encoding="utf-8") as f:
        return Settings.model_validate(yaml.safe_load(f) or {})


@lru_cache
def get_settings() -> Settings:
    return load_settings()
