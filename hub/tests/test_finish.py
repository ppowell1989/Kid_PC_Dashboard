"""After "Finish my game": his time is up, and the match he was in may end first."""
from app import main

from .conftest import ADAM


def beat(parent, **kw):
    return parent.post("/api/device/heartbeat", headers=ADAM, json=kw).json()["time"]


def adam(parent):
    return next(k for k in parent.get("/api/parent/overview").json()["kids"] if k["id"] == "adam")


def test_the_pc_learns_how_long_it_can_last(parent):
    r = parent.get("/api/device/rules", headers=ADAM).json()
    assert r["finish_minutes"] == 45 and r["grace_minutes"] == 3


def test_finishing_is_not_counted_and_parents_see_it(parent):
    assert beat(parent, offline_minutes=60)["lock_reason"] == "time"
    t = beat(parent, running="Fortnite", active=True, finishing=True)
    assert t["used"] == 60                             # so 15 more minutes from a parent are really 15
    now = adam(parent)["now"]
    assert now["kind"] == "game" and now["text"] == "Playing Fortnite" and now["finishing"]
    beat(parent, running="", active=False)
    now = adam(parent)["now"]
    assert now["kind"] == "locked" and not now["finishing"]


def test_time_he_still_has_counts_whatever_the_pc_says(parent):
    assert beat(parent, running="Fortnite", active=True, finishing=True)["used"] == 1


def test_activity_says_how_long_it_took(parent):
    parent.post("/api/device/events", headers=ADAM, json=[{"kind": "finish_game", "detail": "Fortnite, 12 min after time ran out", "at": __import__("datetime").datetime.now().astimezone().isoformat()}])
    assert "Adam finished a game: Fortnite, 12 min after time ran out" in parent.get("/api/parent/feed").text


def test_a_game_waiting_under_a_pause_is_not_counted(parent):
    assert beat(parent, running="Fortnite", active=True)["used"] == 1
    parent.post("/api/parent/kids/adam/pause", json={"minutes": 0})
    main.app.state.db.x("UPDATE status SET counted_at=0")      # a minute later
    t = beat(parent, running="Fortnite", active=True)
    assert t["lock_reason"] == "paused" and t["used"] == 1
    parent.delete("/api/parent/kids/adam/pause")
    assert beat(parent, running="Fortnite", active=True)["used"] == 2
