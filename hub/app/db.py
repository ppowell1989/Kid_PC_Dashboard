"""SQLite storage. One file, no ORM, so it is easy to inspect and back up on TrueNAS."""
from __future__ import annotations

import sqlite3
import threading
from contextlib import contextmanager

SCHEMA = """
CREATE TABLE IF NOT EXISTS games (
    id          INTEGER PRIMARY KEY,
    title       TEXT NOT NULL,
    launcher    TEXT NOT NULL CHECK (launcher IN ('steam','battlenet','gamepass','direct','epic','minecraft')),
    launch_ref  TEXT NOT NULL,          -- steam appid, battle.net product code, gamepass AUMID, exe path, Epic app name, or Minecraft edition
    rating      TEXT DEFAULT '',        -- ESRB, informational
    image_url   TEXT DEFAULT ''
);
CREATE TABLE IF NOT EXISTS approvals (     -- which kid may see which catalogue game
    kid_id   TEXT NOT NULL,
    game_id  INTEGER NOT NULL REFERENCES games(id) ON DELETE CASCADE,
    PRIMARY KEY (kid_id, game_id)
);
CREATE TABLE IF NOT EXISTS usage (         -- minutes played per kid per local day
    kid_id  TEXT NOT NULL,
    day     TEXT NOT NULL,
    minutes INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (kid_id, day)
);
CREATE TABLE IF NOT EXISTS grants (        -- extra minutes a parent approved for a day
    id      INTEGER PRIMARY KEY,
    kid_id  TEXT NOT NULL,
    day     TEXT NOT NULL,
    minutes INTEGER NOT NULL,
    by      TEXT NOT NULL,
    until   TEXT DEFAULT '',            -- ISO local time; set when granted after bedtime
    at      TEXT NOT NULL DEFAULT (datetime('now'))
);
CREATE TABLE IF NOT EXISTS status (        -- last heartbeat per kid
    kid_id       TEXT PRIMARY KEY,
    seen_at      TEXT NOT NULL,
    running      TEXT DEFAULT '',
    counted_at   REAL NOT NULL DEFAULT 0,   -- unix time of the last heartbeat that counted a minute
    locked       INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS requests (
    id          INTEGER PRIMARY KEY,
    kid_id      TEXT NOT NULL,
    kind        TEXT NOT NULL CHECK (kind IN ('game','time','site','admin','gift')),
    detail      TEXT NOT NULL,          -- game title / minutes / domain
    note        TEXT DEFAULT '',
    state       TEXT NOT NULL DEFAULT 'pending' CHECK (state IN ('pending','approved','declined')),
    created_at  TEXT NOT NULL DEFAULT (datetime('now')),
    decided_by  TEXT DEFAULT '',
    decided_at  TEXT DEFAULT ''
);
CREATE TABLE IF NOT EXISTS admin_asks (     -- what a request of kind 'admin' is about: the program that wants administrator rights (adminask.py)
    request_id INTEGER PRIMARY KEY,
    key        TEXT NOT NULL,              -- fingerprint of path, file contents and options
    computer   TEXT DEFAULT '',
    path       TEXT NOT NULL,
    args       TEXT DEFAULT '',
    publisher  TEXT DEFAULT '',            -- '' = not signed by anyone Windows trusts
    game       TEXT DEFAULT '',            -- what he was playing when it asked
    always     INTEGER NOT NULL DEFAULT 0  -- 1 = a parent said yes for every time
);
CREATE INDEX IF NOT EXISTS admin_asks_key ON admin_asks(key);
CREATE TABLE IF NOT EXISTS visits (
    id      INTEGER PRIMARY KEY,
    kid_id  TEXT NOT NULL,
    source  TEXT NOT NULL CHECK (source IN ('chrome','dns')),
    domain  TEXT NOT NULL,
    url     TEXT DEFAULT '',            -- page URL (chrome only)
    title   TEXT DEFAULT '',
    blocked INTEGER NOT NULL DEFAULT 0,
    at      TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS visits_kid_at ON visits(kid_id, at);
CREATE TABLE IF NOT EXISTS sites (         -- parent-managed allow-list additions
    domain TEXT PRIMARY KEY
);
CREATE TABLE IF NOT EXISTS invites (
    code        TEXT PRIMARY KEY,
    kid_id      TEXT NOT NULL,
    friend_name TEXT NOT NULL,
    created_at  TEXT NOT NULL DEFAULT (datetime('now')),
    revoked     INTEGER NOT NULL DEFAULT 0,
    verified_by TEXT DEFAULT ''          -- discord user id when friend_verification = discord_oauth
);
CREATE TABLE IF NOT EXISTS friend_links (   -- links that open a friend's (or relative's) page; see friends.py
    code       TEXT PRIMARY KEY,
    person     TEXT NOT NULL               -- invites.person
);
CREATE TABLE IF NOT EXISTS friend_alerts (  -- browsers and phones that get "Adam is calling" (webpush.py)
    id       INTEGER PRIMARY KEY,
    person   TEXT NOT NULL,
    link     TEXT NOT NULL,                -- the link they opened the page with, so a tap opens the same page
    endpoint TEXT NOT NULL UNIQUE,
    p256dh   TEXT NOT NULL,
    auth     TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS calls (          -- ringing and just-finished calls (calls.py); kept two days
    id          INTEGER PRIMARY KEY AUTOINCREMENT,   -- never used twice: a PC remembers the last one it handled
    caller      TEXT NOT NULL,             -- kid:<id> or friend:<person>
    callee      TEXT NOT NULL,
    caller_name TEXT NOT NULL,
    callee_name TEXT NOT NULL,
    room        TEXT NOT NULL,             -- the voice room they meet in
    conv        TEXT NOT NULL,             -- the chat a missed call is written in
    state       TEXT NOT NULL,             -- ringing / answered / declined / missed
    at          REAL NOT NULL              -- unix time it started ringing
);
CREATE TABLE IF NOT EXISTS device_apps (    -- what the helper reports about managed apps on each PC
    kid_id TEXT NOT NULL,
    app    TEXT NOT NULL,
    state  TEXT NOT NULL,                -- installed / installing / failed / manual
    detail TEXT DEFAULT '',
    at     TEXT NOT NULL,
    PRIMARY KEY (kid_id, app)
);
CREATE TABLE IF NOT EXISTS commands (       -- one-off actions a parent sends to a PC
    id         INTEGER PRIMARY KEY,
    kid_id     TEXT NOT NULL,
    kind       TEXT NOT NULL CHECK (kind IN ('message','restart','shutdown','install_app','open_signin','diagnose','update_drivers','hwtest','hwtest_stop','desktop','curseforge','run_admin')),
    arg        TEXT DEFAULT '',
    state      TEXT NOT NULL DEFAULT 'pending' CHECK (state IN ('pending','done','failed')),
    result     TEXT DEFAULT '',
    created_by TEXT NOT NULL,
    created_at TEXT NOT NULL DEFAULT (datetime('now')),
    done_at    TEXT DEFAULT ''
);
CREATE TABLE IF NOT EXISTS fix_jobs (       -- troubleshooting commands run on a kid's PC, and what came back (fix.py)
    id         INTEGER PRIMARY KEY,
    kid_id     TEXT NOT NULL,
    who        TEXT NOT NULL,              -- admin / kid / screen
    script     TEXT DEFAULT '',
    why        TEXT NOT NULL,
    timeout    INTEGER NOT NULL DEFAULT 60,
    computer   TEXT DEFAULT '',            -- which PC it is for; '' until one takes it
    state      TEXT NOT NULL DEFAULT 'pending',   -- pending / running / done / failed / cancelled
    output     TEXT DEFAULT '',
    exit_code  INTEGER,
    picture    BLOB,                       -- JPEG of his screen, kept a day
    by         TEXT NOT NULL,
    created_at TEXT NOT NULL DEFAULT (datetime('now')),
    started_at TEXT DEFAULT '',
    done_at    TEXT DEFAULT ''
);
CREATE TABLE IF NOT EXISTS events (         -- things the PC reports: game stopped, unapproved game, app installed
    id     INTEGER PRIMARY KEY,
    kid_id TEXT NOT NULL,
    kind   TEXT NOT NULL,
    detail TEXT DEFAULT '',
    at     TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS events_kid_at ON events(kid_id, at);
CREATE TABLE IF NOT EXISTS pauses (         -- "pause now": locked until a parent resumes or the time passes
    kid_id TEXT PRIMARY KEY,
    until  TEXT NOT NULL,
    by     TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS searches (        -- search terms read from Chrome's history on the kid PC
    id      INTEGER PRIMARY KEY,
    kid_id  TEXT NOT NULL,
    term    TEXT NOT NULL,
    at      TEXT NOT NULL,
    flagged INTEGER NOT NULL DEFAULT 0,
    UNIQUE (kid_id, term, at)
);
CREATE TABLE IF NOT EXISTS chat (           -- every chat message; conv says which conversation (see chat.py)
    id     INTEGER PRIMARY KEY,
    sender TEXT NOT NULL,                     -- display name
    kid_id TEXT,                              -- set when a kid sent it
    text   TEXT NOT NULL,
    at     TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS playtimes (      -- per kid, per day of week; no row = config.yaml defaults
    kid_id        TEXT NOT NULL,
    weekday       INTEGER NOT NULL CHECK (weekday BETWEEN 0 AND 6),   -- 0 = Monday
    daily_minutes INTEGER NOT NULL,
    bedtime       TEXT NOT NULL DEFAULT '',  -- "HH:MM", "" = none
    windows       TEXT NOT NULL DEFAULT '[]', -- JSON [["15:30","17:30"], ...]; [] = any time before bedtime
    updated_by    TEXT NOT NULL DEFAULT '',
    updated_at    TEXT NOT NULL DEFAULT (datetime('now')),
    PRIMARY KEY (kid_id, weekday)
);
CREATE TABLE IF NOT EXISTS game_installs (  -- where each approved game stands on each kid's PC, as the helper last said
    kid_id      TEXT NOT NULL,
    game_id     INTEGER NOT NULL REFERENCES games(id) ON DELETE CASCADE,
    state       TEXT NOT NULL DEFAULT 'queued',   -- see installs.STATES
    detail      TEXT DEFAULT '',                  -- the helper's own words, for the parents
    done_bytes  INTEGER NOT NULL DEFAULT 0,
    total_bytes INTEGER NOT NULL DEFAULT 0,
    retry       INTEGER NOT NULL DEFAULT 0,       -- bumped by "Try again"; the helper starts over when it changes
    at          TEXT NOT NULL DEFAULT '',         -- last report from the PC
    PRIMARY KEY (kid_id, game_id)
);
CREATE TABLE IF NOT EXISTS game_play (      -- per kid, per catalogue game: minutes played and when last played
    kid_id  TEXT NOT NULL,
    game_id INTEGER NOT NULL REFERENCES games(id) ON DELETE CASCADE,
    minutes INTEGER NOT NULL DEFAULT 0,
    last_at TEXT NOT NULL,
    PRIMARY KEY (kid_id, game_id)
);
CREATE TABLE IF NOT EXISTS kv (key TEXT PRIMARY KEY, value TEXT);
CREATE TABLE IF NOT EXISTS push_devices (      -- parents' phones that get alerts from the hub (see push.py)
    id         INTEGER PRIMARY KEY,
    token      TEXT NOT NULL UNIQUE,           -- Apple's push token for the app on that phone
    parent     TEXT NOT NULL,
    name       TEXT NOT NULL DEFAULT '',
    env        TEXT NOT NULL DEFAULT 'production',   -- production (App Store, TestFlight) or sandbox (run from Xcode)
    bundle_id  TEXT NOT NULL,
    cats       TEXT NOT NULL DEFAULT '[]',     -- JSON list of push.CATS keys this phone wants
    created_at TEXT NOT NULL DEFAULT (datetime('now')),
    seen_at    TEXT NOT NULL DEFAULT (datetime('now')),
    last_ok    TEXT DEFAULT '',
    last_error TEXT DEFAULT ''
);
CREATE TABLE IF NOT EXISTS setup_codes (    -- one command a parent pastes on a new PC to make it a kid's PC
    code       TEXT PRIMARY KEY,
    kid_id     TEXT NOT NULL,
    created_by TEXT NOT NULL,
    expires_at REAL NOT NULL,             -- unix time
    used_at    TEXT DEFAULT '',           -- last time a PC used it (it keeps working until it expires, so a failed run can be repeated)
    used_by    TEXT DEFAULT ''            -- the PC's computer name
);
CREATE TABLE IF NOT EXISTS console_links (   -- a parent's linked console account (today: Nintendo); token never leaves the hub
    provider  TEXT PRIMARY KEY,
    token     TEXT NOT NULL,
    label     TEXT DEFAULT '',
    linked_by TEXT DEFAULT '',
    linked_at TEXT DEFAULT '',
    synced_at TEXT DEFAULT '',
    error     TEXT DEFAULT ''
);
CREATE TABLE IF NOT EXISTS console_devices (  -- each console on a linked account
    provider     TEXT NOT NULL,
    device_id    TEXT NOT NULL,
    name         TEXT DEFAULT '',
    model        TEXT DEFAULT '',
    limit_kid    TEXT DEFAULT '',             -- the console's own daily limit follows this kid's time left ('' = leave it alone)
    stop_game    INTEGER NOT NULL DEFAULT 1,  -- also turn on "Suspend software" so the game stops at the limit
    limit_now    INTEGER,                     -- the console's limit today as last read or set
    limit_set_at TEXT DEFAULT '',
    extra_time   INTEGER NOT NULL DEFAULT 0,
    stops_game   INTEGER NOT NULL DEFAULT 0,
    seen_at      TEXT DEFAULT '',
    PRIMARY KEY (provider, device_id)
);
CREATE TABLE IF NOT EXISTS console_players (  -- user profiles on a console, matched by a parent to a kid
    provider  TEXT NOT NULL,
    device_id TEXT NOT NULL,
    player_id TEXT NOT NULL,
    nickname  TEXT DEFAULT '',
    kid_id    TEXT DEFAULT '',                 -- '' = not counted toward anyone
    PRIMARY KEY (provider, device_id, player_id)
);
CREATE TABLE IF NOT EXISTS console_usage (    -- a player's minutes on a console for a local day (Nintendo's running total)
    provider  TEXT NOT NULL,
    device_id TEXT NOT NULL,
    player_id TEXT NOT NULL,
    day       TEXT NOT NULL,
    minutes   INTEGER NOT NULL DEFAULT 0,
    games     TEXT DEFAULT '[]',
    PRIMARY KEY (provider, device_id, player_id, day)
);
CREATE TABLE IF NOT EXISTS playtime_dates (  -- a parent's change for one date (holiday, vacation): wins over the weekday rule
    kid_id        TEXT NOT NULL,
    day           TEXT NOT NULL,              -- YYYY-MM-DD, local
    daily_minutes INTEGER NOT NULL,
    bedtime       TEXT NOT NULL DEFAULT '',
    windows       TEXT NOT NULL DEFAULT '[]',
    label         TEXT NOT NULL DEFAULT '',   -- "Thanksgiving", "Beach week"
    updated_by    TEXT NOT NULL DEFAULT '',
    PRIMARY KEY (kid_id, day)
);
CREATE TABLE IF NOT EXISTS sessions (        -- stretches of play and of voice calls, built from the PC's check-ins
    id         INTEGER PRIMARY KEY,
    kid_id     TEXT NOT NULL,
    kind       TEXT NOT NULL,                 -- play / voice
    what       TEXT NOT NULL,                 -- the game's name, or the voice room (family / friends)
    started_at TEXT NOT NULL,
    ended_at   TEXT NOT NULL                  -- last check-in seen in it; moves forward while it lasts
);
CREATE INDEX IF NOT EXISTS sessions_kid ON sessions(kid_id, kind, ended_at);
CREATE TABLE IF NOT EXISTS kids_added (      -- kids a parent added from the dashboard (config.yaml kids still work)
    id              TEXT PRIMARY KEY,
    name            TEXT NOT NULL,
    device_token    TEXT NOT NULL,
    extension_token TEXT NOT NULL,
    added_by        TEXT NOT NULL DEFAULT '',
    added_at        TEXT NOT NULL DEFAULT (datetime('now'))
);
CREATE TABLE IF NOT EXISTS devices (         -- each computer a kid's PC software runs on, from its check-ins
    kid_id     TEXT NOT NULL,
    computer   TEXT NOT NULL,                 -- Windows' computer name
    name       TEXT NOT NULL DEFAULT '',      -- a parent's name for it: "Adam's PC", "Adam's laptop"
    first_seen TEXT NOT NULL,
    last_seen  TEXT NOT NULL,
    PRIMARY KEY (kid_id, computer)
);
CREATE TABLE IF NOT EXISTS chat_members (    -- people a parent added to a chat beyond its own kid and friend
    conv     TEXT NOT NULL,
    kind     TEXT NOT NULL,                   -- kid / friend / relative / parent
    who      TEXT NOT NULL,                   -- kid id, the friend's or relative's invite code, or the parent's name
    from_id  INTEGER NOT NULL DEFAULT 0,      -- they see messages after this one, not what was said before
    added_by TEXT NOT NULL DEFAULT '',
    added_at TEXT NOT NULL DEFAULT (datetime('now')),
    PRIMARY KEY (conv, kind, who)
);
CREATE TABLE IF NOT EXISTS purchases (       -- a parent buying a game for a kid on the store's own checkout (see purchases.py)
    id           INTEGER PRIMARY KEY,
    kid_id       TEXT NOT NULL,
    game_id      INTEGER NOT NULL REFERENCES games(id) ON DELETE CASCADE,
    store        TEXT NOT NULL,                   -- steam / battlenet / epic / gamepass
    price        TEXT DEFAULT '',                 -- what the hub showed (Steam's price, e.g. "$19.99"); never card details
    state        TEXT NOT NULL DEFAULT 'started' CHECK (state IN ('started','bought','cancelled')),
    started_by   TEXT NOT NULL,
    started_at   TEXT NOT NULL,
    bought_at    TEXT DEFAULT '',
    confirmed    TEXT DEFAULT '',                 -- how the hub knew it arrived: steam, epic, pc or parent
    confirmed_by TEXT DEFAULT '',                 -- the parent, when confirmed = parent
    request_id   INTEGER                          -- the kid's request it answers, if any
);
CREATE TABLE IF NOT EXISTS chat_groups (     -- a group chat a parent started (see chat.py); its people are in chat_members
    id         TEXT PRIMARY KEY,               -- 'group-<random>', also the chat's conv
    created_by TEXT NOT NULL DEFAULT '',
    created_at TEXT NOT NULL DEFAULT (datetime('now')),
    ended      INTEGER NOT NULL DEFAULT 0,      -- 1 = a parent ended it: nobody can write, parents can still read it
    ended_at   TEXT DEFAULT ''
);
CREATE TABLE IF NOT EXISTS chat_group_asks (  -- a kid asking for a group chat; a parent says yes (the group is made) or no
    id         INTEGER PRIMARY KEY,
    kid_id     TEXT NOT NULL,
    name       TEXT NOT NULL DEFAULT '',
    members    TEXT NOT NULL DEFAULT '[]',     -- JSON [{kind, who}] the hub resolved from what he picked (never shown to the PC)
    note       TEXT DEFAULT '',
    state      TEXT NOT NULL DEFAULT 'pending',   -- pending / approved / declined
    created_at TEXT NOT NULL DEFAULT (datetime('now')),
    decided_by TEXT DEFAULT '',
    decided_at TEXT DEFAULT '',
    group_id   TEXT DEFAULT ''
);
CREATE TABLE IF NOT EXISTS chat_names (      -- a parent's name for a chat ("Minecraft crew")
    conv TEXT PRIMARY KEY,
    name TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS mail (            -- emails to a kid's own address (sign-in codes and the like), see mailcodes.py
    id         INTEGER PRIMARY KEY,
    kid_id     TEXT NOT NULL,
    service    TEXT DEFAULT '',              -- Steam, Battle.net, Epic Games...
    sender     TEXT DEFAULT '',
    subject    TEXT DEFAULT '',
    code       TEXT DEFAULT '',              -- the verification code found in it, if any
    body       TEXT DEFAULT '',              -- the message as plain text, for a parent to open
    message_id TEXT DEFAULT '',
    uid        INTEGER DEFAULT 0,
    at         TEXT NOT NULL,                -- when it was sent (UTC ISO)
    seen       INTEGER NOT NULL DEFAULT 0    -- a parent pressed Done on Home
);
CREATE INDEX IF NOT EXISTS mail_at ON mail(at);
"""


MIGRATIONS = [
    ("requests", "ref", "TEXT DEFAULT ''"),
    ("requests", "reason", "TEXT DEFAULT ''"),
    ("status", "game_id", "INTEGER"),            # catalogue game running now, so a brother can join it
    ("status", "voice", "TEXT DEFAULT ''"),      # voice room the kid is in: '', 'family' or 'friends'   # parent's note when deciding, shown to the kid   # e.g. "steam:291550" when the kid picked an exact game
    ("invites", "revoked_at", "TEXT DEFAULT ''"),   # when a parent revoked it; old revoked links are pruned
    # 'friend' = one kid's friend (voice + their own chat with that kid); 'relative' = a family member outside the
    # house (Grandma, an aunt, a cousin): not tied to one kid, chats only in the groups a parent puts them in.
    ("invites", "kind", "TEXT NOT NULL DEFAULT 'friend'"),
    ("invites", "person", "TEXT NOT NULL DEFAULT ''"),   # rows of the same friend (one per kid) share this; see friends.py
    # 1 = the hub puts this game on the kid's PC by itself. Approvals made before automatic installs existed
    # stay 0 (the kid installs them from Get more games), so an upgrade never starts a pile of big downloads.
    ("approvals", "auto_install", "INTEGER NOT NULL DEFAULT 0"),
    ("approvals", "approved_at", "TEXT DEFAULT ''"),   # when a parent approved it, so his home screen can say "New"

    # Clearer install status: what the store is doing in a few words, when the state, stage or progress last moved
    # (not just when the PC last reported), and the download speed worked out from progress between reports.
    ("game_installs", "stage", "TEXT DEFAULT ''"),
    ("game_installs", "changed_at", "TEXT DEFAULT ''"),
    ("game_installs", "rate", "REAL NOT NULL DEFAULT 0"),   # bytes per second, smoothed
    ("game_installs", "remove", "INTEGER NOT NULL DEFAULT 0"),   # 1 = a parent asked for it to come off the PC
    ("game_installs", "store_log", "TEXT DEFAULT ''"),   # the store's own last words about it (Steam's log lines)
    # Chat beyond the one family room: the kids' own chat and one chat per invited friend, with pictures and links.
    ("chat", "conv", "TEXT NOT NULL DEFAULT 'family'"),   # family / kids / friend-<hash of invite code>
    ("chat", "friend", "INTEGER NOT NULL DEFAULT 0"),     # 1 = an invited friend sent it from the invite page
    ("chat", "picture", "TEXT DEFAULT ''"),               # media key of the picture (a clip's still frame for a video); see media.py
    ("chat", "video", "TEXT DEFAULT ''"),                 # media key of a video clip
    ("chat", "links", "TEXT DEFAULT '[]'"),               # JSON list of the links in the text
    ("chat", "flagged", "INTEGER NOT NULL DEFAULT 0"),    # a word from the flag list (same list as searches)
    ("chat", "removed_by", "TEXT DEFAULT ''"),            # parent who hid it from the kids
    ("chat", "held", "TEXT DEFAULT ''"),                  # why the picture check held it ('' = shown); a parent releases it
    # Xbox (Microsoft Family Safety) members are console players too; these only matter for provider 'xbox'.
    ("console_players", "role", "TEXT DEFAULT ''"),              # Family Safety role: User (child) or Admin (organizer)
    ("console_players", "enforce", "INTEGER NOT NULL DEFAULT 0"),  # 1 = block his Xbox when he is locked on the hub
    ("console_players", "blocked", "INTEGER NOT NULL DEFAULT 0"),  # Xbox blocked right now, as last read or set
    ("console_players", "hub_block", "TEXT DEFAULT ''"),          # until when the hub blocked it ('' = hub didn't)
    ("status", "finishing", "INTEGER NOT NULL DEFAULT 0"),        # time is up and he is finishing the match he was in
    ("grants", "points", "INTEGER NOT NULL DEFAULT 0"),           # Skylight points paid for these minutes (0 = not bought)
    # Games paid for with Skylight points: the kid offers points with his request (held, not taken), a parent's Buy takes
    # them, cancelling that purchase gives them back. See skylight.game_offer.
    ("requests", "points", "INTEGER NOT NULL DEFAULT 0"),         # points he offered for this game (0 = a plain ask)
    ("requests", "price", "TEXT DEFAULT ''"),                     # the store price the points were worked out from
    ("requests", "asked_by", "TEXT NOT NULL DEFAULT ''"),         # who asked, when it wasn't the kid ("Claude", fix.py)
    ("admin_asks", "own_game", "INTEGER NOT NULL DEFAULT 0"),     # 1 = the launcher of one of his games: any yes counts every time
    ("purchases", "points", "INTEGER NOT NULL DEFAULT 0"),        # points taken in Skylight when the parent pressed Buy
    ("purchases", "points_member", "TEXT DEFAULT ''"),            # whose Skylight points (so they can go back)
    ("purchases", "points_back", "INTEGER NOT NULL DEFAULT 0"),   # 1 = given back (the purchase was cancelled)
    # How the brothers can play a game with each other: 'online' (each from his own PC), 'same_screen' (one PC, two
    # controllers) or '' (one player, or not known). Read from Steam's store categories; a parent can change it.
    ("games", "together", "TEXT NOT NULL DEFAULT ''"),
]


class DB:
    def __init__(self, path: str):
        self._conn = sqlite3.connect(path, check_same_thread=False, isolation_level=None)
        self._conn.row_factory = sqlite3.Row
        self._conn.execute("PRAGMA foreign_keys = ON")
        self._conn.execute("PRAGMA journal_mode = WAL")
        self._conn.executescript(SCHEMA)
        for table, col, decl in MIGRATIONS:   # columns added after a table first shipped
            cols = {r["name"] for r in self._conn.execute(f"PRAGMA table_info({table})")}
            if col not in cols:
                self._conn.execute(f"ALTER TABLE {table} ADD COLUMN {col} {decl}")
        self._conn.execute("CREATE INDEX IF NOT EXISTS chat_conv_id ON chat(conv, id)")
        self._widen_launchers()
        self._lock = threading.Lock()

    # (table, end of its old CHECK list, the same with the new values). SQLite can't ALTER a CHECK, but widening one may
    # be done by editing the stored table definition, since every existing row already passes the wider check
    # (sqlite.org/lang_altertable.html, "other kinds of changes"). Hubs made before Epic (then Minecraft) and before the PCs page's
    # Sign in button have the narrower lists.
    WIDEN = [
        ("games", "'gamepass','direct')", "'gamepass','direct','epic')"),
        ("games", "'gamepass','direct','epic')", "'gamepass','direct','epic','minecraft')"),
        ("commands", "'shutdown','install_app')", "'shutdown','install_app','open_signin')"),
        ("commands", "'install_app','open_signin')", "'install_app','open_signin','diagnose')"),
        ("commands", "'open_signin','diagnose')", "'open_signin','diagnose','update_drivers')"),
        ("commands", "'diagnose','update_drivers')", "'diagnose','update_drivers','hwtest','hwtest_stop')"),
        ("commands", "'hwtest','hwtest_stop')", "'hwtest','hwtest_stop','desktop')"),
        ("commands", "'hwtest_stop','desktop')", "'hwtest_stop','desktop','curseforge')"),
        ("commands", "'desktop','curseforge')", "'desktop','curseforge','run_admin')"),
        ("requests", "'game','time','site')", "'game','time','site','admin')"),
        ("requests", "'time','site','admin')", "'time','site','admin','gift')"),
    ]

    def _widen_launchers(self) -> None:
        for table, old, new in self.WIDEN:
            row = self._conn.execute("SELECT sql FROM sqlite_master WHERE type='table' AND name=?", (table,)).fetchone()
            if not row or new in row["sql"] or old not in row["sql"]:
                continue
            version = self._conn.execute("PRAGMA schema_version").fetchone()[0]
            self._conn.execute("PRAGMA writable_schema = ON")
            try:
                self._conn.execute("UPDATE sqlite_master SET sql = replace(sql, ?, ?) WHERE type='table' AND name=?", (old, new, table))
                self._conn.execute(f"PRAGMA schema_version = {int(version) + 1}")
            finally:
                self._conn.execute("PRAGMA writable_schema = OFF")
            ok = self._conn.execute("PRAGMA integrity_check").fetchone()[0]
            if ok != "ok":
                raise RuntimeError(f"{table} check widening failed: {ok}")

    @contextmanager
    def tx(self):
        with self._lock:
            self._conn.execute("BEGIN")
            try:
                yield self._conn
                self._conn.execute("COMMIT")
            except Exception:
                self._conn.execute("ROLLBACK")
                raise

    def q(self, sql: str, args=()) -> list[dict]:
        with self._lock:
            return [dict(r) for r in self._conn.execute(sql, args).fetchall()]

    def one(self, sql: str, args=()) -> dict | None:
        rows = self.q(sql, args)
        return rows[0] if rows else None

    def x(self, sql: str, args=()) -> int:
        with self._lock:
            cur = self._conn.execute(sql, args)
            return cur.lastrowid
