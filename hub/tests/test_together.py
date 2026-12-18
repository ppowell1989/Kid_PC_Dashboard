"""How the brothers can play a game together: read from Steam's store categories, shown on the kid's tile, changeable by a parent."""
from .conftest import ADAM


def test_steam_categories_become_the_together_label():
    from app.main import together_from_categories
    assert together_from_categories({2, 1, 38, 39}) == "online"          # online co-op beats same screen
    assert together_from_categories({2, 36}) == "online"                 # online PvP: still two PCs
    assert together_from_categories({2, 39, 24}) == "same_screen"        # LEGO: one screen only
    assert together_from_categories({2, 22}) == ""                      # one player


def test_new_steam_game_gets_its_label_and_the_pc_sees_it(parent, monkeypatch):
    from app import main
    kinds = {"620": "online", "920210": "same_screen", "433340": ""}

    async def fake_app(appid, db=None):
        return {"appid": appid, "name": f"Game {appid}", "image_url": "", "together": kinds[appid]}
    monkeypatch.setattr(main, "steam_app", fake_app)
    for appid in kinds:
        r = parent.post("/api/parent/games", json={"launcher": "steam", "launch_ref": appid, "approved_for": ["adam"]})
        assert r.status_code == 201, r.text
    games = {g["launch_ref"]: g for g in parent.get("/api/device/rules", headers=ADAM).json()["games"]}
    assert {k: games[k]["together"] for k in kinds} == kinds

    gid = games["433340"]["id"]
    assert parent.patch(f"/api/parent/games/{gid}", json={"together": "online"}).status_code == 200
    assert parent.patch(f"/api/parent/games/{gid}", json={"together": "split"}).status_code == 422
    assert parent.patch("/api/parent/games/9999", json={"together": ""}).status_code == 404
    by_id = {g["id"]: g for g in parent.get("/api/parent/games").json()}
    assert by_id[gid]["together"] == "online"


def test_parent_can_set_the_label_when_adding(parent, monkeypatch):
    from app import main

    async def fake_app(appid, db=None):
        return {"appid": appid, "name": "Overcooked", "image_url": "", "together": ""}
    monkeypatch.setattr(main, "steam_app", fake_app)
    r = parent.post("/api/parent/games", json={"launcher": "steam", "launch_ref": "1243830", "together": "online"})
    gid = r.json()["id"]
    assert {g["id"]: g for g in parent.get("/api/parent/games").json()}[gid]["together"] == "online"
