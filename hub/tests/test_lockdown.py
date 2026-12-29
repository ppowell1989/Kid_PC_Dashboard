"""Lockdown switches: the program allow-list, programs a parent lets through, and the Steam store."""
from tests.conftest import ADAM

TUE = "2026-11-24"
STRAY = "C:\\Users\\adam\\Downloads\\Cool Game.exe"


def test_lockdown_is_on_by_default_and_reaches_the_pc(parent):
    lock = parent.get("/api/device/rules", headers=ADAM).json()["lockdown"]
    assert lock == {"app_control": True, "steam_store": False, "steam_community": True, "steam_store_until": None, "allowed": []}
    adam = next(k for k in parent.get("/api/parent/overview").json()["kids"] if k["id"] == "adam")
    assert adam["lockdown"]["app_control"] is True


def test_switches_are_per_kid(parent):
    r = parent.put("/api/parent/kids/adam/lockdown", json={"steam_store": True})
    assert r.status_code == 200 and r.json()["steam_store"] is True and r.json()["app_control"] is True
    parent.put("/api/parent/kids/adam/lockdown", json={"app_control": False})
    lock = parent.get("/api/device/rules", headers=ADAM).json()["lockdown"]
    assert lock["app_control"] is False and lock["steam_store"] is True
    barrett = parent.get("/api/device/rules", headers={"Authorization": "Bearer tok-barrett"}).json()["lockdown"]
    assert barrett["app_control"] is True and barrett["steam_store"] is False


def test_steam_community_has_its_own_switch(parent):
    """Adding Steam friends needs the community pages; the store stays closed whichever way that switch is."""
    r = parent.put("/api/parent/kids/adam/lockdown", json={"steam_community": False}).json()
    assert r["steam_community"] is False and r["steam_store"] is False
    parent.put("/api/parent/kids/adam/lockdown", json={"steam_store": True})
    lock = parent.get("/api/device/rules", headers=ADAM).json()["lockdown"]
    assert lock["steam_community"] is False and lock["steam_store"] is True


def test_blocked_program_shows_in_activity_with_allow(parent):
    parent.post("/api/device/events", headers=ADAM, json=[{"kind": "app_blocked", "detail": STRAY, "at": f"{TUE}T11:00:00"}])
    item = next(i for i in parent.get("/api/parent/feed?kid=adam").json()["items"] if i.get("path"))
    assert item["group"] == "blocked" and "Cool Game" in item["text"] and item["path"] == STRAY and item["allowed"] is False
    assert parent.post("/api/parent/kids/adam/allowed-apps", json={"path": STRAY}).status_code == 200
    assert parent.get("/api/device/rules", headers=ADAM).json()["lockdown"]["allowed"] == [STRAY]
    item = next(i for i in parent.get("/api/parent/feed?kid=adam").json()["items"] if i.get("path"))
    assert item["allowed"] is True
    # Twice is once; removing takes it off the PC's list again.
    parent.post("/api/parent/kids/adam/allowed-apps", json={"path": STRAY})
    assert len(parent.get("/api/parent/kids/adam/lockdown").json()["allowed"]) == 1
    parent.delete("/api/parent/kids/adam/allowed-apps", params={"path": STRAY})
    assert parent.get("/api/device/rules", headers=ADAM).json()["lockdown"]["allowed"] == []


def test_only_real_windows_paths_can_be_allowed(parent):
    for bad in ["C:\\", "notepad.exe", "C:\\Games\\..\\Windows\\x.exe", "\\\\server\\share\\x.exe", "C:\\a<b>.exe"]:
        assert parent.post("/api/parent/kids/adam/allowed-apps", json={"path": bad}).status_code == 422, bad
    assert parent.post("/api/parent/kids/adam/allowed-apps", json={"path": "D:\\Games\\Itch"}).status_code == 200


def test_lockdown_needs_a_parent(client):
    assert client.put("/api/parent/kids/adam/lockdown", json={"app_control": False}).status_code == 401
    assert client.post("/api/parent/kids/adam/allowed-apps", json={"path": STRAY}).status_code == 401
