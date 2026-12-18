"""A parent's "Check the PC": the hub queues a diagnose command, the PC posts its report, the parent reads it."""
from tests.conftest import ADAM

BARRETT = {"Authorization": "Bearer tok-barrett"}


def test_check_the_pc_round_trip(parent):
    assert parent.get("/api/parent/kids/adam/diagnostics").json() == {"at": None, "report": None}
    cid = parent.post("/api/parent/kids/adam/diagnostics").json()["id"]
    cmds = parent.get("/api/device/rules", headers=ADAM).json()["commands"]
    assert any(c["id"] == cid and c["kind"] == "diagnose" for c in cmds)

    report = {"kid_here": True, "steam": {"content_log": ["AppID 220200 update canceled : Failed to start update (No subscription)"]}}
    assert parent.post("/api/device/diagnostics", json=report, headers=ADAM).status_code == 204
    assert parent.post(f"/api/device/commands/{cid}", json={"ok": True, "result": "report sent"}, headers=ADAM).status_code == 200

    got = parent.get("/api/parent/kids/adam/diagnostics").json()
    assert got["at"] and got["report"]["steam"]["content_log"][0].startswith("AppID 220200")
    # Each kid's report is his own.
    assert parent.get("/api/parent/kids/barrett/diagnostics").json()["report"] is None


def test_diagnostics_needs_the_device_and_a_sane_body(parent):
    assert parent.post("/api/device/diagnostics", json={"x": 1}).status_code in (401, 403)
    assert parent.post("/api/device/diagnostics", json=[1, 2], headers=ADAM).status_code == 422
    assert parent.post("/api/device/diagnostics", content=b"{" + b" " * 900_000 + b"}", headers=ADAM).status_code == 413
    # The plain command endpoint takes it too, for scripts.
    assert parent.post("/api/parent/kids/barrett/commands", json={"kind": "diagnose"}).status_code == 201
    parent.post("/api/parent/logout")
    assert parent.get("/api/parent/kids/adam/diagnostics").status_code in (401, 403)


def test_older_hub_database_takes_diagnose(tmp_path):
    """A hub.db made before "Check the PC" has a commands table that refuses the new kind until it is widened."""
    import sqlite3

    from app.db import DB

    path = str(tmp_path / "hub.db")
    con = sqlite3.connect(path)
    con.execute("""CREATE TABLE commands (id INTEGER PRIMARY KEY, kid_id TEXT NOT NULL,
        kind TEXT NOT NULL CHECK (kind IN ('message','restart','shutdown','install_app','open_signin')),
        arg TEXT DEFAULT '', state TEXT NOT NULL DEFAULT 'pending' CHECK (state IN ('pending','done','failed')),
        result TEXT DEFAULT '', created_by TEXT NOT NULL, created_at TEXT NOT NULL DEFAULT (datetime('now')), done_at TEXT DEFAULT '')""")
    con.execute("INSERT INTO commands(kid_id,kind,created_by) VALUES('adam','open_signin','Patrick')")
    con.commit()
    con.close()
    db = DB(path)
    db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,?,?,?)", ("adam", "diagnose", "", "Patrick"))
    assert [r["kind"] for r in db.q("SELECT kind FROM commands ORDER BY id")] == ["open_signin", "diagnose"]


def test_pc_events_sort_with_hub_events(parent):
    """The PC stamps in UTC, the hub in its own zone: both are stored in the hub's zone so Activity sorts right."""
    parent.post("/api/device/events", json=[{"kind": "app_installed", "detail": "epic", "at": "2026-11-24T16:30:00.1234567+00:00"}], headers=ADAM)
    from app.db import DB
    import os
    db = DB(os.environ["HUB_DB"])
    at = db.one("SELECT at FROM events WHERE kind='app_installed'")["at"]
    assert at.startswith("2026-11-24T16:30:00") and at.endswith("+00:00")   # the tests' hub runs on UTC


def test_hub_time_converts_to_the_family_zone():
    from app.main import _hub_time
    assert _hub_time("2026-11-30T03:32:30.9367860+00:00", "America/New_York").startswith("2026-11-29T22:32:30")
    assert _hub_time("not a time", "America/New_York") == "not a time"


def test_drivers_rule_pin_and_update_command(parent):
    """Drivers keep themselves current by default; a parent can pin the NVIDIA driver or switch it off, and ask now."""
    assert parent.get("/api/device/rules", headers=ADAM).json()["drivers"] == {"auto": True, "nvidia_pin": ""}
    assert parent.put("/api/parent/kids/adam/drivers", json={"auto": True, "nvidia_pin": "621.14"}).status_code == 200
    assert parent.get("/api/device/rules", headers=ADAM).json()["drivers"] == {"auto": True, "nvidia_pin": "621.14"}
    assert parent.get("/api/device/rules", headers=BARRETT).json()["drivers"]["nvidia_pin"] == ""
    assert parent.put("/api/parent/kids/adam/drivers", json={"nvidia_pin": "latest; rm"}).status_code == 422
    cid = parent.post("/api/parent/kids/adam/commands", json={"kind": "update_drivers"}).json()["id"]
    assert any(c["id"] == cid and c["kind"] == "update_drivers" for c in parent.get("/api/device/rules", headers=ADAM).json()["commands"])


def test_crash_and_heat_events_read_plainly(parent):
    parent.post("/api/device/events", json=[{"kind": "pc_crash", "detail": "blue screen 0x116", "at": "2026-12-18T04:05:00+00:00"},
                                             {"kind": "pc_hot", "detail": "Graphics card running hot: 88°C", "at": "2026-12-18T04:06:00+00:00"}], headers=ADAM)
    from app.portal import EVENT_WORDS
    for kind in ("pc_crash", "pc_hot", "gpu_reset", "driver_updated", "driver_update_failed", "clock_fixed"):
        assert kind in EVENT_WORDS


def test_older_hub_database_takes_update_drivers(tmp_path):
    import sqlite3

    from app.db import DB

    path = str(tmp_path / "hub.db")
    con = sqlite3.connect(path)
    con.execute("""CREATE TABLE commands (id INTEGER PRIMARY KEY, kid_id TEXT NOT NULL,
        kind TEXT NOT NULL CHECK (kind IN ('message','restart','shutdown','install_app','open_signin','diagnose')),
        arg TEXT DEFAULT '', state TEXT NOT NULL DEFAULT 'pending' CHECK (state IN ('pending','done','failed')),
        result TEXT DEFAULT '', created_by TEXT NOT NULL, created_at TEXT NOT NULL DEFAULT (datetime('now')), done_at TEXT DEFAULT '')""")
    con.commit()
    con.close()
    db = DB(path)
    db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,?,?,?)", ("adam", "update_drivers", "", "Patrick"))


def test_an_event_from_a_pc_whose_clock_is_ahead_gets_the_hubs_time():
    """Both real PCs ran ~15 h fast on their first night; their events sat at the top of Activity until that hour."""
    from datetime import datetime, timedelta, timezone
    from app.main import _hub_time
    ahead = (datetime.now(timezone.utc) + timedelta(hours=15)).isoformat()
    got = datetime.fromisoformat(_hub_time(ahead, "America/New_York"))
    assert abs((got - datetime.now(timezone.utc)).total_seconds()) < 60
    near = (datetime.now(timezone.utc) + timedelta(minutes=2)).isoformat()
    assert abs((datetime.fromisoformat(_hub_time(near, "UTC")) - datetime.fromisoformat(near)).total_seconds()) < 1
