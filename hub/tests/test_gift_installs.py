"""A game a kid accepted as a Steam gift is approved and installs by itself; Family View's "not allowed" is said out loud."""
import json
import time

import pytest

from tests.conftest import ADAM

STORE = {"418530": ("Spelunky 2", "game"), "332310": ("LEGO Worlds", "game"), "641000": ("LEGO Worlds: Classic Space Pack", "dlc"),
         "99": ("Not For Kids", "game"), "413150": ("Stardew Valley", "game")}


def get_db():
    from app import main
    return main.get_db()


@pytest.fixture(autouse=True)
def store(monkeypatch):
    """Steam's store page answers for the apps in the returned dict only."""
    from app import main
    known = dict(STORE)

    async def steam_app(appid, db=None):
        if appid not in known:
            return {}
        name, kind = known[appid]
        return {"appid": appid, "name": name, "type": kind, "image_url": "https://x/y.jpg", "adult": appid == "99"}

    monkeypatch.setattr(main, "steam_app", steam_app)
    return known


def report(c, *packages, family_view=None):
    gifts = [{"package": p, "at": int(time.time() - days * 86400), "apps": apps} for p, days, apps in packages]
    assert c.post("/api/device/steam", headers=ADAM, json={"gifts": gifts, "family_view": family_view}).status_code == 204


def games(c, kid="adam"):
    [pc] = [p for p in c.get("/api/parent/installs").json()["pcs"] if p["id"] == kid]
    return {g["title"]: g for g in pc["games"]}


def events(kind):
    return [e["detail"] for e in get_db().q("SELECT detail FROM events WHERE kind=?", (kind,))]


def test_an_accepted_gift_goes_on_his_install_list_and_not_his_brothers(parent):
    report(parent, (1, 0, [418530]), (2, 0, [332310]), (3, 0, [641000]))
    assert set(games(parent)) == {"Spelunky 2", "LEGO Worlds"} and all(g["install"] for g in games(parent).values())
    assert games(parent, "barrett") == {}
    assert sorted(events("gift_game")) == ["LEGO Worlds", "Spelunky 2"]
    report(parent, (1, 0, [418530]))
    assert len(events("gift_game")) == 2


def test_a_gift_game_a_parent_takes_away_stays_away(parent):
    report(parent, (1, 0, [418530]))
    gid = games(parent)["Spelunky 2"]["game_id"]
    parent.put(f"/api/parent/games/{gid}/kids/adam", json={"approved": False})
    report(parent, (1, 0, [418530]), (7, 0, [418530]))
    assert games(parent) == {}


def test_old_gifts_are_left_alone(parent):
    report(parent, (1, 8, [418530]))
    assert games(parent) == {}


def test_steam_not_answering_is_tried_again(parent, store):
    page = store.pop("332310")
    report(parent, (1, 0, [418530, 332310]))
    assert set(games(parent)) == {"Spelunky 2"}
    store["332310"] = page
    report(parent, (1, 0, [418530, 332310]))
    assert set(games(parent)) == {"Spelunky 2", "LEGO Worlds"} and len(events("gift_game")) == 2


def test_an_adult_only_game_is_a_parents_choice(parent):
    report(parent, (1, 0, [99]))
    report(parent, (1, 0, [99]))
    [r] = parent.get("/api/parent/requests").json()
    assert r["kind"] == "game" and r["ref"] == "steam:99" and games(parent) == {}


def test_a_game_family_view_holds_back_is_said_once_and_on_his_page(parent):
    from app import config, push
    report(parent, (1, 0, [418530]), (2, 0, [413150]), family_view=[413150])
    report(parent, (1, 0, [418530]), (2, 0, [413150]), family_view=[413150])
    assert events("family_view_blocked") == ["Spelunky 2"]
    a = push._event_alert(config.get_settings(), get_db().one("SELECT * FROM events WHERE kind='family_view_blocked'"))
    assert a["cat"] == "installs" and "Adam in Steam" in a["body"] and "Spelunky 2" in a["body"]
    get_db().x("UPDATE game_installs SET state='installed'")
    g = games(parent)
    assert g["Spelunky 2"]["plain"]["label"] == "Allow it in Steam" and g["Stardew Valley"]["plain"]["label"] == "Installed"
    report(parent, family_view=[413150, 418530])
    assert games(parent)["Spelunky 2"]["plain"]["label"] == "Installed"


def test_family_view_off_holds_nothing_back(parent):
    report(parent, (1, 0, [418530]), family_view=None)
    get_db().x("UPDATE game_installs SET state='installed'")
    assert events("family_view_blocked") == [] and games(parent)["Spelunky 2"]["plain"]["label"] == "Installed"
    assert json.loads(get_db().one("SELECT value FROM kv WHERE key='family_view:adam'")["value"]) is None


def test_only_the_pc_may_report(client):
    assert client.post("/api/device/steam", json={"gifts": []}).status_code in (401, 403)
