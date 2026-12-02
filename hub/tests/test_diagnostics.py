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
    assert parent.post("/api/device/diagnostics", content=b"{" + b" " * 300_000 + b"}", headers=ADAM).status_code == 413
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
