"""The overnight hardware test: a parent starts it, the PC sends its report as it goes, the parent reads the verdict."""
from tests.conftest import ADAM


def test_hwtest_round_trip(parent):
    assert parent.get("/api/parent/kids/adam/hwtest").json() == {"at": None, "report": None}
    r = parent.post("/api/parent/kids/adam/hwtest", json={"plan": "quick"})
    assert r.status_code == 201
    cid = r.json()["id"]
    cmds = parent.get("/api/device/rules", headers=ADAM).json()["commands"]
    assert any(c["id"] == cid and c["kind"] == "hwtest" and c["arg"] == "quick" for c in cmds)

    report = {"state": "running", "plan": "quick", "parts": [{"name": "gpu", "state": "pass", "reasons": ["no calculation errors"]}],
              "samples": [{"t": "2026-12-18T00:00:00-05:00", "gpu_temp": 61.0}]}
    assert parent.post("/api/device/hwtest", json=report, headers=ADAM).status_code == 204
    got = parent.get("/api/parent/kids/adam/hwtest").json()
    assert got["at"] and got["report"]["parts"][0]["state"] == "pass" and got["report"]["samples"]
    assert "samples" not in parent.get("/api/parent/kids/adam/hwtest?samples=false").json()["report"]

    stop = parent.delete("/api/parent/kids/adam/hwtest").json()["id"]
    cmds = parent.get("/api/device/rules", headers=ADAM).json()["commands"]
    assert any(c["id"] == stop and c["kind"] == "hwtest_stop" for c in cmds)


def test_hwtest_checks(parent):
    assert parent.post("/api/parent/kids/adam/hwtest", json={"plan": "forever"}).status_code == 422
    assert parent.post("/api/device/hwtest", json={"x": 1}).status_code in (401, 403)
    assert parent.post("/api/device/hwtest", json=[1], headers=ADAM).status_code == 422
    assert parent.post("/api/parent/kids/adam/commands", json={"kind": "hwtest", "arg": "full"}).status_code == 201


def test_older_hub_database_takes_hwtest(tmp_path):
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
    db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,?,?,?)", ("adam", "hwtest", "full", "Patrick"))
    db.x("INSERT INTO commands(kid_id,kind,arg,created_by) VALUES(?,?,?,?)", ("adam", "hwtest_stop", "", "Patrick"))
