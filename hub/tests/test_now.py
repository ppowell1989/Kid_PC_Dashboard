"""The "what is he doing right now" line on each kid's card on the parent dashboard's Home."""
from tests.conftest import ADAM

NOON = "2026-11-24T12:00:00"   # conftest freezes "now" at Tuesday 24 Nov 2026, noon in the hub's zone


def adam(parent):
    return next(k for k in parent.get("/api/parent/overview").json()["kids"] if k["id"] == "adam")["now"]


def test_offline_until_the_pc_checks_in(parent):
    assert adam(parent)["kind"] == "offline"


def test_playing_a_game_names_it_with_its_art_and_time(parent):
    gid = parent.post("/api/parent/games", json={"title": "World of Warcraft: Forever", "launcher": "battlenet", "launch_ref": "WoWF",
                                                 "approved_for": ["adam"]}).json()["id"]
    for _ in range(2):
        parent.post("/api/device/heartbeat", headers=ADAM, json={"active": True, "running": "World of Warcraft: Forever", "game_id": gid})
    n = adam(parent)
    assert n["kind"] == "game" and n["text"] == "Playing World of Warcraft: Forever"
    assert n["minutes"] == 1 and n["image_url"].startswith("https://")


def test_home_screen(parent):
    parent.post("/api/device/heartbeat", headers=ADAM, json={"active": True, "running": ""})
    assert adam(parent)["text"] == "On the home screen"


def test_on_the_web_names_the_site_he_has_open(parent):
    parent.post("/api/device/history", headers=ADAM, json={"visits": [
        {"url": "https://www.khanacademy.org/math", "title": "Math | Khan Academy", "at": "2026-11-24T11:55:00"}]})
    parent.post("/api/device/heartbeat", headers=ADAM, json={"active": True, "running": "Chrome"})
    n = adam(parent)
    assert n["kind"] == "web" and n["text"] == "On khanacademy.org" and n["detail"] == "Math | Khan Academy"


def test_an_old_page_is_not_what_he_is_on_now(parent):
    parent.post("/api/device/history", headers=ADAM, json={"visits": [
        {"url": "https://www.youtube.com/", "title": "YouTube", "at": "2026-11-24T09:00:00"}]})
    parent.post("/api/device/heartbeat", headers=ADAM, json={"active": True, "running": "Chrome"})
    assert adam(parent)["text"] == "On the web"


def test_voice_call_is_shown_alongside(parent):
    parent.post("/api/device/heartbeat", headers=ADAM, json={"active": True, "running": "", "voice": "family"})
    assert adam(parent)["voice"] == "In family voice"


def test_paused_shows_locked(parent):
    parent.post("/api/device/heartbeat", headers=ADAM, json={"active": True, "running": ""})
    parent.post("/api/parent/kids/adam/pause", json={"minutes": 0})
    n = adam(parent)
    assert n["kind"] == "locked" and n["detail"] == "Paused by a parent"


def test_activity_feed_survives_every_command_kind(parent):
    # Check the PC, driver updates and the hardware test used to make the whole Activity page fail.
    for kind in ("diagnose", "update_drivers", "hwtest", "open_signin"):
        parent.post("/api/parent/kids/adam/commands", json={"kind": kind, "arg": "battlenet" if kind == "open_signin" else ""})
    parent.post("/api/parent/kids/adam/diagnostics")
    r = parent.get("/api/parent/feed?kid=adam&group=parents")
    assert r.status_code == 200
    texts = [i["text"] for i in r.json()["items"]]
    assert any("Check the PC" in t for t in texts) and any("Battle.net sign-in" in t for t in texts)
