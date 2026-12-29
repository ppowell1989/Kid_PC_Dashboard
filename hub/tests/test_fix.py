"""Troubleshooting access: the switch, the key for when nobody is home, jobs to a PC and back, and who may do what."""
import base64
import os

from tests.conftest import ADAM

BARRETT = {"Authorization": "Bearer tok-barrett"}
AWAY = {"CF-Connecting-IP": "203.0.113.9"}
JPEG = b"\xff\xd8\xff\xe0 a picture"


def on(parent, kid="adam"):
    r = parent.put(f"/api/parent/kids/{kid}/fix", json={"on": True, "password": "pw"})
    assert r.status_code == 200, r.text
    return r.json()


def key(parent):
    return {"Authorization": "Bearer " + parent.post("/api/parent/fix-key", json={"password": "pw"}).json()["key"]}


def nxt(client, who=ADAM, computer="ADAM-PC"):
    return client.get("/api/device/fix/next", params={"computer": computer}, headers=who).json()


def run(client, headers=None, kid="adam", **body):
    return client.post(f"/api/fix/{kid}/run", json={"who": "admin", "why": "check Steam", "script": "Get-Date", **body}, headers=headers or {})


def test_off_until_a_parent_gives_the_password(parent):
    assert parent.get("/api/device/rules", headers=ADAM).json()["fix"] is False
    assert run(parent).status_code == 409
    assert parent.put("/api/parent/kids/adam/fix", json={"on": True}).status_code == 401
    assert parent.put("/api/parent/kids/adam/fix", json={"on": True, "password": "guess"}).status_code == 401
    assert on(parent)["by"] == "Patrick"
    assert parent.get("/api/device/rules", headers=ADAM).json()["fix"] is True
    assert parent.get("/api/device/rules", headers=BARRETT).json()["fix"] is False
    kids = {k["id"]: k for k in parent.get("/api/parent/overview").json()["kids"]}
    assert kids["adam"]["fix"]["on"] and not kids["barrett"]["fix"]["on"]


def test_a_job_goes_to_that_pc_and_its_output_comes_back(parent):
    on(parent)
    jid = run(parent).json()["id"]
    assert nxt(parent, BARRETT, "B-PC")["job"] is None
    assert nxt(parent)["job"] == {"id": jid, "who": "admin", "script": "Get-Date", "timeout": 60}
    assert parent.get(f"/api/fix/jobs/{jid}").json()["state"] == "running"
    # Another kid's PC can't answer for it.
    assert parent.post(f"/api/device/fix/{jid}", json={"ok": True}, headers=BARRETT).status_code == 404
    assert parent.post(f"/api/device/fix/{jid}", json={"ok": True, "exit_code": 0, "output": "Monday"}, headers=ADAM).status_code == 200
    j = parent.get(f"/api/fix/jobs/{jid}").json()
    assert (j["state"], j["output"], j["exit_code"], j["computer"], j["by"]) == ("done", "Monday", 0, "ADAM-PC", "Patrick")
    texts = [i["text"] for i in parent.get("/api/parent/feed?kid=adam").json()["items"]]
    assert "Patrick ran a troubleshooting command on Adam's PC: check Steam" in texts
    assert "Patrick turned on troubleshooting access to Adam's PC" in texts


def test_screen_picture_round_trip_and_gone_after_a_day(parent):
    from datetime import datetime, timedelta, timezone
    from app import retention
    from app.db import DB
    on(parent)
    jid = run(parent, who="screen", script="").json()["id"]
    nxt(parent)
    assert parent.post(f"/api/device/fix/{jid}", json={"ok": True, "picture": base64.b64encode(b"<html>").decode()}, headers=ADAM).status_code == 422
    parent.post(f"/api/device/fix/{jid}", json={"ok": True, "picture": base64.b64encode(JPEG).decode()}, headers=ADAM)
    assert parent.get(f"/api/fix/jobs/{jid}").json()["has_picture"] == 1
    r = parent.get(f"/api/parent/fix/jobs/{jid}/picture")
    assert r.content == JPEG and r.headers["content-type"] == "image/jpeg"
    db = DB(os.environ["HUB_DB"])
    retention.prune(db, datetime.now(timezone.utc))
    assert parent.get(f"/api/parent/fix/jobs/{jid}/picture").status_code == 200
    retention.prune(db, datetime.now(timezone.utc) + timedelta(days=2))
    assert parent.get(f"/api/parent/fix/jobs/{jid}/picture").status_code == 404
    assert parent.get(f"/api/fix/jobs/{jid}").json()["state"] == "done"      # the log line stays


def test_switching_off_cancels_what_is_waiting(parent):
    on(parent)
    jid = run(parent).json()["id"]
    assert parent.put("/api/parent/kids/adam/fix", json={"on": False}).json()["on"] is False
    assert nxt(parent) == {"on": False, "job": None}
    assert parent.get(f"/api/fix/jobs/{jid}").json()["state"] == "cancelled"


def test_a_job_cut_off_by_a_restart_is_reported(parent):
    on(parent)
    jid = run(parent).json()["id"]
    nxt(parent)
    nxt(parent)      # the helper came back and asks again
    j = parent.get(f"/api/fix/jobs/{jid}").json()
    assert j["state"] == "failed" and "restarted" in j["output"]


def test_a_job_for_one_of_two_computers(parent):
    for c in ("DESK", "LAPTOP"):
        parent.post("/api/device/heartbeat", json={"computer": c}, headers=ADAM)
    on(parent)
    assert run(parent, computer="NOPE").status_code == 422
    jid = run(parent, computer="LAPTOP").json()["id"]
    assert nxt(parent, computer="DESK")["job"] is None
    assert nxt(parent, computer="LAPTOP")["job"]["id"] == jid


def test_bad_jobs_are_refused(parent):
    on(parent)
    assert run(parent, script="  ").status_code == 422
    assert run(parent, script="x" * 10_001).status_code == 422
    assert run(parent, why="").status_code == 422
    assert run(parent, timeout=9999).status_code == 422
    assert run(parent, who="root").status_code == 422


def test_from_outside_only_the_key_can_run_things(parent):
    parent.put("/api/parent/remote", json={"mode": "parents", "address": "https://kids.example.com"})
    on(parent)
    k = key(parent)
    # A dashboard session from outside reads the log but runs nothing, and can't make a key.
    assert run(parent, headers=AWAY).status_code == 403
    assert parent.get("/api/parent/kids/adam/fix", headers=AWAY).status_code == 200
    assert parent.post("/api/parent/fix-key", json={"password": "pw"}, headers=AWAY).status_code == 403
    parent.cookies.clear()
    assert run(parent, headers=AWAY).status_code == 401
    assert run(parent, headers={**AWAY, "Authorization": "Bearer kpcfix_wrong"}).status_code == 401
    jid = run(parent, headers={**AWAY, **k}).json()["id"]
    nxt(parent)
    parent.post(f"/api/device/fix/{jid}", json={"ok": True, "output": "hi"}, headers=ADAM)
    assert parent.get(f"/api/fix/jobs/{jid}?wait=5", headers={**AWAY, **k}).json()["by"] == "Claude"
    assert [x["id"] for x in parent.get("/api/fix", headers={**AWAY, **k}).json()["kids"] if x["on"]] == ["adam"]
    # The key opens nothing else: not the switch, the dashboard, or a PC's own endpoints.
    assert parent.put("/api/parent/kids/barrett/fix", json={"on": True, "password": "pw"}, headers={**AWAY, **k}).status_code == 401
    assert parent.get("/api/parent/overview", headers={**AWAY, **k}).status_code == 401
    assert parent.get("/api/device/rules", headers={**AWAY, **k}).status_code == 403
    assert parent.get("/api/device/rules", headers=k).status_code == 401
    assert run(parent, headers={**AWAY, **k}, kid="barrett").status_code == 409


def test_with_away_from_home_off_the_key_works_only_at_home(parent):
    on(parent)
    k = key(parent)
    assert parent.get("/api/fix", headers={**AWAY, **k}).status_code == 403
    assert parent.get("/api/fix", headers=k).status_code == 200


def test_a_new_or_deleted_key_ends_the_old_one(parent):
    assert parent.post("/api/parent/fix-key", json={"password": "no"}).status_code == 401
    old, new = key(parent), key(parent)
    assert parent.get("/api/fix", headers=old).status_code == 401
    assert parent.get("/api/fix", headers=new).status_code == 200
    state = parent.get("/api/parent/fix-key").json()
    assert state["exists"] and state["used_at"] and "key" not in state and "hash" not in state
    parent.delete("/api/parent/fix-key")
    assert parent.get("/api/fix", headers=new).status_code == 401


def test_parents_phones_hear_about_it(parent):
    from app.config import get_settings
    from app.db import DB
    from app.push import _event_alert
    on(parent)
    k = key(parent)
    for _ in range(3):
        parent.get("/api/fix", headers=k)
    ev = DB(os.environ["HUB_DB"]).q("SELECT * FROM events WHERE kind LIKE 'fix_%' ORDER BY id")
    assert [e["kind"] for e in ev] == ["fix_on", "fix_key_made", "fix_key_used"]      # used: once, not per call
    alerts = [_event_alert(get_settings(), e) for e in ev]
    assert all(a["cat"] == "security" for a in alerts) and "Adam's PC" in alerts[0]["title"]


def test_claude_can_ask_for_a_website_but_a_parent_decides(parent):
    from app import push
    from app.config import get_settings
    from app.main import app
    k = key(parent)
    ask = lambda site: parent.post("/api/fix/adam/site", headers=k, json={"site": site, "why": "EA sign-in page won't open"})
    assert ask("accounts.ea.com").status_code == 409   # access is off
    on(parent)
    push.scan(app.state.db, get_settings())
    assert ask("*").status_code == 422
    assert ask("wikipedia.org").status_code == 409     # allowed already
    rid = ask("https://www.epicgames.com/id/").json()["id"]
    assert ask("epicgames.com/id").json()["id"] == rid
    assert parent.get(f"/api/fix/sites/{rid}", headers=k).json()["state"] == "pending"
    alerts = [a["title"] for a in push.scan(app.state.db, get_settings()) if a["cat"] == "requests"]
    assert alerts == ["Claude asks to open epicgames.com/id on Adam's PC"]
    rules = lambda: parent.get("/api/device/rules", headers=ADAM).json()
    assert rules()["pending_requests"] == [] and "epicgames.com/id" not in rules()["web"]["allowed_sites"]
    parent.post(f"/api/parent/requests/{rid}", json={"approve": True})
    assert parent.get(f"/api/fix/sites/{rid}", headers=k).json()["state"] == "approved"
    assert "epicgames.com/id" in rules()["web"]["allowed_sites"]
    assert [c for c in rules()["commands"] if c["kind"] == "message"] == []   # Adam didn't ask, so he isn't told
    assert "Claude asked for epicgames.com/id: approved by Patrick" in [i["text"] for i in parent.get("/api/parent/feed?kid=adam").json()["items"]]
