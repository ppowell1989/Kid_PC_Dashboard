"""Administrator requests: the PC names a program, a parent answers from the phone, the PC runs just that one."""
from app import push
from tests.conftest import ADAM

ASK = {"computer": "ADAM_GAMING", "program": "Easy Anti-Cheat", "path": "C:\\Games\\Cool\\EasyAntiCheat_Setup.exe", "args": "install 123",
       "sha256": "a" * 64, "publisher": "Epic Games Inc.", "game": "Cool Game"}


def get_db():
    from app import main
    return main.get_db()


def get_settings():
    from app import config
    return config.get_settings()


def ask(c, headers=ADAM, **kw):
    return c.post("/api/device/admin-asks", headers=headers, json={**ASK, **kw})


def commands(c, headers=ADAM):
    return [x for x in c.get("/api/device/rules", headers=headers).json()["commands"] if x["kind"] == "run_admin"]


def test_yes_sends_the_pc_one_command(parent):
    r = ask(parent).json()
    assert r["state"] == "pending" and ask(parent).json() == r          # asking twice is one request
    [req] = parent.get("/api/parent/requests").json()
    assert req["kind"] == "admin" and req["detail"] == "Easy Anti-Cheat" and req["admin"]["publisher"] == "Epic Games Inc."
    assert commands(parent) == []
    assert parent.post(f"/api/parent/requests/{r['id']}", json={"approve": True}).status_code == 200
    [c] = commands(parent)
    assert c["arg"] == str(r["id"])
    assert commands(parent, {"Authorization": "Bearer tok-barrett"}) == []
    assert ask(parent).json()["id"] != r["id"]                          # "once" means once: the next time it asks again


def test_every_time_is_only_that_exact_program_for_that_kid(parent):
    r = ask(parent).json()
    parent.post(f"/api/parent/requests/{r['id']}", json={"approve": True, "always": True})
    assert ask(parent).json() == {"id": r["id"], "state": "approved"}
    assert ask(parent, sha256="b" * 64).json()["state"] == "pending"    # an update, or a swapped file
    assert ask(parent, args="uninstall").json()["state"] == "pending"
    assert ask(parent, headers={"Authorization": "Bearer tok-barrett"}).json()["state"] == "pending"


def test_no_is_quiet_for_a_while_and_runs_nothing(parent):
    r = ask(parent).json()
    parent.post(f"/api/parent/requests/{r['id']}", json={"approve": False})
    assert commands(parent) == [] and ask(parent).json()["state"] == "declined"
    get_db().x("UPDATE requests SET decided_at=datetime('now','-20 minutes')")
    assert ask(parent).json()["state"] == "pending"


def test_an_old_ask_can_no_longer_be_approved(parent):
    r = ask(parent).json()
    db = get_db()
    db.x("UPDATE requests SET created_at=datetime('now','-3 hours')")
    assert parent.post(f"/api/parent/requests/{r['id']}", json={"approve": True}).status_code == 409
    assert commands(parent) == [] and parent.get("/api/parent/requests").json() == []
    assert ask(parent).json()["state"] == "pending"                     # nobody said no, so it may ask again


def test_alert_has_yes_and_no(parent):
    db = get_db()
    settings = get_settings()
    push.scan(db, settings)
    r = ask(parent, publisher="").json()
    [a] = push.scan(db, settings)
    assert a["category"] == "REQUEST" and a["request_id"] == r["id"]
    assert "Easy Anti-Cheat" in a["title"] and "Unknown maker" in a["body"] and "Cool Game" in a["body"]


def test_only_the_pc_asks_and_only_a_parent_answers(client):
    assert client.post("/api/device/admin-asks", json=ASK).status_code == 401
    assert client.post("/api/device/requests", headers=ADAM, json={"kind": "admin", "detail": "x"}).status_code == 422
    rid = ask(client).json()["id"]
    assert client.post(f"/api/parent/requests/{rid}", json={"approve": True}).status_code == 401


def test_too_many_waiting(parent):
    for i in range(10):
        assert ask(parent, args=str(i)).status_code == 200
    assert ask(parent, args="more").status_code == 429


def test_a_games_own_launcher_needs_one_yes(parent):
    """Marvel Rivals (2026-12-23): a yes on the alert counted for one start, and the next one asked again."""
    db, settings = get_db(), get_settings()
    push.scan(db, settings)
    r = ask(parent, own_game=True).json()
    [a] = push.scan(db, settings)
    assert "every time" in a["body"]
    [req] = parent.get("/api/parent/requests").json()
    assert req["admin"]["own_game"] == 1
    parent.post(f"/api/parent/requests/{r['id']}", json={"approve": True})
    assert ask(parent, own_game=True).json() == {"id": r["id"], "state": "approved"}
    assert ask(parent, own_game=True, sha256="b" * 64).json()["state"] == "pending"     # the game updated its launcher
