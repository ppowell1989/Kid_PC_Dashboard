"""Start fresh: the chats and history go, everything that is set up stays, and a backup is made first."""
import os
import sqlite3
from pathlib import Path

from tests.conftest import ADAM
from tests.test_chat import invite, picture


def _db():
    from app.main import app
    return app.state.db


def _n(table, where="1"):
    return _db().one(f"SELECT COUNT(*) n FROM {table} WHERE {where}")["n"]


def test_start_fresh_empties_history_and_keeps_the_setup(parent):
    db = _db()
    invite(parent, name="Max")
    gone = invite(parent, name="Old friend")
    parent.delete(f"/api/parent/invites/{gone}")
    parent.post("/api/parent/chat", json={"text": "test"})
    parent.post("/api/parent/chat/picture", json={"data": picture(), "text": ""})
    people = [{"kind": "kid", "who": "adam"}, {"kind": "parent", "who": "Patrick"}]
    live = parent.post("/api/parent/groups", json={"name": "Crew", "members": people}).json()["id"]
    ended = parent.post("/api/parent/groups", json={"name": "Test group", "members": people}).json()["id"]
    parent.delete(f"/api/parent/groups/{ended}")
    gid = parent.post("/api/parent/games", json={"title": "Chess", "launcher": "steam", "launch_ref": "1", "kid_ids": ["adam"]}).json()["id"]
    db.x("INSERT INTO approvals(kid_id,game_id) VALUES('adam',?) ON CONFLICT DO NOTHING", (gid,))
    db.x("INSERT INTO game_play(kid_id,game_id,minutes,last_at) VALUES('adam',?,5,'2026-11-20T10:00:00')", (gid,))
    db.x("INSERT INTO sessions(kid_id,kind,what,started_at,ended_at) VALUES('adam','play','Chess','2026-11-20T10:00:00','2026-11-20T10:05:00')")
    db.x("INSERT INTO events(kid_id,kind,detail,at) VALUES('adam','game_installed','Chess','2026-11-20T10:00:00')")
    for day in ("2026-11-20", "2026-11-24"):   # the tests' today is 2026-11-24
        db.x("INSERT INTO usage(kid_id,day,minutes) VALUES('adam',?,10)", (day,))
        db.x("INSERT INTO grants(kid_id,day,minutes,by) VALUES('adam',?,15,'Patrick')", (day,))
    done = db.x("INSERT INTO requests(kid_id,kind,detail,state) VALUES('adam','time','15','approved')")
    waiting = db.x("INSERT INTO requests(kid_id,kind,detail) VALUES('adam','time','30')")
    asks = {a: db.x("INSERT INTO requests(kid_id,kind,detail,state) VALUES('adam','admin','Setup','approved')") for a in (0, 1)}
    for always, rid in asks.items():
        db.x("INSERT INTO admin_asks(request_id,key,path,always) VALUES(?,?,'C:/setup.exe',?)", (rid, f"k{always}", always))
    before = parent.get("/api/parent/overview").json()["kids"][0]["time"]
    messages = _n("chat")

    r = parent.post("/api/parent/start-fresh")
    assert r.status_code == 200, r.text

    for table in ("chat", "sessions", "game_play", "events", "visits", "searches"):
        assert _n(table) == 0, table
    assert {x["id"] for x in db.q("SELECT id FROM requests")} == {waiting, asks[1]} and done
    assert [a["request_id"] for a in db.q("SELECT request_id FROM admin_asks")] == [asks[1]]   # "every time" still holds
    assert [g["id"] for g in db.q("SELECT id FROM chat_groups")] == [live]
    assert _n("chat_members", f"conv='{ended}'") == 0 and _n("chat_members", f"conv='{live}'") == 2
    assert [i["friend_name"] for i in db.q("SELECT friend_name FROM invites")] == ["Max"]
    assert _n("games") == 1 and _n("approvals") == 1
    assert parent.get("/api/parent/overview").json()["kids"][0]["time"] == before   # today's time left doesn't jump
    data = Path(os.environ["HUB_DB"]).parent
    assert list((data / "chat-pictures").iterdir()) == []

    saved = data / "backups" / r.json()["backup"]
    assert len(list((saved / "chat-pictures").iterdir())) == 1
    with sqlite3.connect(saved / "hub.db") as c:
        assert c.execute("SELECT COUNT(*) FROM chat").fetchone()[0] == messages


def test_new_messages_show_in_open_chats_after_a_clean_up(parent):
    """An open chat asks for messages after the last number it saw, so numbers never start over."""
    for clean in (lambda: parent.post("/api/parent/start-fresh"), lambda: parent.delete("/api/parent/history/chat")):
        for t in ("one", "two", "three"):
            last = parent.post("/api/parent/chat", json={"text": t}).json()["id"]
        assert clean().status_code == 200
        assert clean().status_code == 200   # nothing left to clean is fine too
        parent.post("/api/parent/chat", json={"text": "hello again"})
        assert [m["text"] for m in parent.get(f"/api/device/chat?after={last}", headers=ADAM).json()] == ["hello again"]


def test_no_backup_no_deleting(parent, monkeypatch):
    from app import retention

    def broken(*a):
        raise OSError("disk full")
    monkeypatch.setattr(retention, "backup", broken)
    parent.post("/api/parent/chat", json={"text": "keep me"})
    assert parent.post("/api/parent/start-fresh").status_code == 507
    assert _n("chat") == 1


def test_only_a_parent_can_start_fresh(client):
    assert client.post("/api/parent/start-fresh").status_code == 401
    assert client.post("/api/parent/start-fresh", headers=ADAM).status_code == 401
