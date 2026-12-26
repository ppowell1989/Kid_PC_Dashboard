"""Steam gifts: the PC says Steam has one, a parent says yes, the Steam store opens on his PC for a while."""
from datetime import datetime, timezone

from app import push
from tests.conftest import ADAM

BARRETT = {"Authorization": "Bearer tok-barrett"}


def get_db():
    from app import main
    return main.get_db()


def gift(c, headers=ADAM):
    r = c.post("/api/device/events", headers=headers, json=[{"kind": "steam_gift", "detail": "", "at": "2026-12-26T14:29:25+00:00"}])
    assert r.status_code == 204


def lock(c, headers=ADAM):
    return c.get("/api/device/rules", headers=headers).json()["lockdown"]


def test_yes_opens_the_store_for_a_while_on_his_pc_only(parent):
    gift(parent)
    gift(parent)                                                    # Steam shows it at every start: still one question
    [r] = parent.get("/api/parent/requests").json()
    assert r["kind"] == "gift" and r["kid_id"] == "adam" and lock(parent)["steam_store_until"] is None
    assert parent.post(f"/api/parent/requests/{r['id']}", json={"approve": True}).status_code == 200
    until = datetime.fromisoformat(lock(parent)["steam_store_until"])
    assert 28 < (until - datetime.now(timezone.utc)).total_seconds() / 60 <= 30
    assert lock(parent)["steam_store"] is False and lock(parent, BARRETT)["steam_store_until"] is None
    gift(parent)                                                    # the restarted Steam shows it again, now with the page
    assert parent.get("/api/parent/requests").json() == []
    msg = [x for x in parent.get("/api/device/rules", headers=ADAM).json()["commands"] if x["kind"] == "message"]
    assert "30 minutes" in msg[-1]["arg"]


def test_it_closes_by_itself_and_a_gift_still_waiting_asks_again(parent):
    get_db().x("INSERT INTO kv(key,value) VALUES('lockdown:adam','{\"steam_store_until\": \"2026-12-26T10:00:00+00:00\"}')")
    assert lock(parent)["steam_store_until"] is None
    gift(parent)
    assert len(parent.get("/api/parent/requests").json()) == 1


def test_no_keeps_it_closed_and_quiet_for_a_while(parent):
    gift(parent)
    [r] = parent.get("/api/parent/requests").json()
    parent.post(f"/api/parent/requests/{r['id']}", json={"approve": False})
    gift(parent)
    assert parent.get("/api/parent/requests").json() == [] and lock(parent)["steam_store_until"] is None
    get_db().x("UPDATE requests SET decided_at=datetime('now','-13 hours')")
    gift(parent)
    assert len(parent.get("/api/parent/requests").json()) == 1


def test_other_switches_leave_it_open_and_the_store_switch_closes_it(parent):
    gift(parent)
    [r] = parent.get("/api/parent/requests").json()
    parent.post(f"/api/parent/requests/{r['id']}", json={"approve": True})
    parent.put("/api/parent/kids/adam/lockdown", json={"steam_community": False})
    assert lock(parent)["steam_store_until"]
    parent.put("/api/parent/kids/adam/lockdown", json={"steam_store": False})
    assert lock(parent)["steam_store_until"] is None


def test_a_kid_cannot_ask_for_it_himself(parent):
    assert parent.post("/api/device/requests", headers=ADAM, json={"kind": "gift", "detail": "x"}).status_code == 422


def test_the_alert_can_be_answered_from_the_phone(parent):
    from app import config
    gift(parent)
    a = push._request_alert(get_db(), config.get_settings(), get_db().one("SELECT * FROM requests"))
    assert a["title"] == "Adam got a Steam gift" and a["category"] == "REQUEST"


def test_an_older_database_takes_the_new_kind(tmp_path):
    import sqlite3
    from app.db import DB
    p = tmp_path / "old.db"
    DB(str(p))
    c = sqlite3.connect(p)
    c.execute("PRAGMA writable_schema=ON")
    c.execute("UPDATE sqlite_master SET sql=replace(sql, ?, ?) WHERE name='requests'", ("'admin','gift')", "'admin')"))
    c.commit()
    c.close()
    DB(str(p)).x("INSERT INTO requests(kid_id,kind,detail) VALUES('adam','gift','Steam gift')")
