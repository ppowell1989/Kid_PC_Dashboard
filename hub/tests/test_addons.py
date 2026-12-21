"""World of Warcraft add-ons: a parent opens CurseForge on the kid's PC from the PCs page."""
from .conftest import ADAM

BARRETT = {"Authorization": "Bearer tok-barrett"}


def open_it(parent, arg="30", kid="adam"):
    return parent.post(f"/api/parent/kids/{kid}/commands", json={"kind": "curseforge", "arg": arg})


def test_opening_curseforge_sends_it_to_that_pc(parent):
    assert open_it(parent).status_code == 201
    rules = parent.get("/api/device/rules", headers=ADAM).json()
    assert [(c["kind"], c["arg"]) for c in rules["commands"]] == [("curseforge", "30")]
    assert parent.get("/api/device/rules", headers=BARRETT).json()["commands"] == []
    assert any("opened CurseForge" in e["text"] for e in parent.get("/api/parent/feed").json()["items"])


def test_minutes_are_checked_and_it_can_be_ended(parent):
    assert open_it(parent, "999").status_code == 422
    assert open_it(parent, "off").status_code == 201


def test_a_locked_screen_says_so_instead_of_opening_behind_it(parent):
    assert parent.post("/api/parent/kids/adam/pause", json={"minutes": 30}).status_code in (200, 201)
    r = open_it(parent)
    assert r.status_code == 409 and "locked" in r.json()["detail"]
    assert parent.get("/api/device/rules", headers=ADAM).json()["commands"] == []


def test_the_button_shows_only_for_a_kid_with_warcraft(parent):
    parent.post("/api/parent/games", json={"title": "WoW Forever", "launcher": "battlenet", "launch_ref": "WoWF", "approved_for": ["adam"]})
    kids = {k["id"]: k["warcraft"] for k in parent.get("/api/parent/overview").json()["kids"]}
    assert kids["adam"] is True and kids["barrett"] is False
