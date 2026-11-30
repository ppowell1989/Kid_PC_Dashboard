"""Games paid for with Skylight chore points: 100 points = $35 by default. He offers points with his request (held,
not taken); a parent's Buy takes them in Skylight; a no, or a cancelled purchase, leaves him his points."""
import pytest

from app import skylight

from .conftest import ADAM
from .test_skylight import FakeSkylight, link

BARRETT = {"Authorization": "Bearer tok-barrett"}


@pytest.fixture
def shop(monkeypatch):
    """Skylight (Adam 100 points, Barrett 4) and Steam prices: 996770 is $29.99, 291550 is free."""
    from app import main
    fake = FakeSkylight()
    fake.points = {"11": 100, "12": 4}
    monkeypatch.setattr(skylight, "call", fake.call)
    skylight._balances.update(at=0.0, by_member={}, error="")

    async def fake_app(appid, db=None):
        return {"appid": appid, "name": f"Game {appid}", "free": appid == "291550", "price": "" if appid == "291550" else "$29.99"}
    monkeypatch.setattr(main, "steam_app", fake_app)
    return fake


def ask(client, title="Moving Out", ref="steam:996770", points=1, headers=ADAM):
    return client.post("/api/device/requests", headers=headers, json={"kind": "game", "detail": title, "ref": ref, "points": points})


def setup(parent):
    link(parent)
    parent.get("/api/parent/skylight")   # picks the household and matches the kids by name


def test_rate_and_rounding():
    cfg = {"game_points": 100, "game_dollars": 35}
    assert skylight.price_cents("$29.99") == 2999 and skylight.price_cents("$1,299.00") == 129900 and skylight.price_cents("") is None
    assert skylight.points_for(cfg, 3500) == 100 and skylight.points_for(cfg, 2999) == 86 and skylight.points_for(cfg, 6999) == 200
    assert skylight.points_for({"game_points": 50, "game_dollars": 10}, 1999) == 100


def test_offering_points_holds_them_and_buy_takes_them(parent, client, shop):
    setup(parent)
    r = ask(client)
    assert r.status_code == 201, r.text and r.json()["points"] == 86
    [req] = parent.get("/api/parent/requests").json()
    assert req["points"] == 86 and req["price"] == "$29.99"
    # Held, not taken: Skylight still says 100, his screen says 14 to spend.
    assert shop.points["11"] == 100
    pts = parent.get("/api/device/rules", headers=ADAM).json()["points"]
    assert pts["balance"] == 14 and pts["held"] == 86
    assert parent.get("/api/parent/skylight").json()["held"]["adam"] == 86
    # Held points can't pay for a second game.
    assert ask(client, "Other", "steam:100").status_code == 400

    r = parent.post("/api/parent/purchases", json={"kid_id": "adam", "ref": "steam:996770", "request_id": req["id"]})
    assert r.status_code == 201, r.text
    p = r.json()["purchase"]
    assert shop.points["11"] == 14 and p["points"] == 86
    assert ("POST", "/frames/900/reward_points", {"category_ids": ["11"], "points": -86}) in shop.calls
    msg = [c for c in parent.get("/api/device/rules", headers=ADAM).json()["commands"] if c["kind"] == "message"][-1]["arg"]
    assert "You paid 86 points and have 14 left" in msg
    assert parent.get("/api/device/rules", headers=ADAM).json()["points"]["held"] == 0
    feed = parent.get("/api/parent/feed").json()["items"]
    assert any("Paid 86 Skylight points for Game 996770 ($29.99)" in i["text"] for i in feed), [i["text"] for i in feed]

    # Not bought after all: the points go back.
    r = parent.post(f"/api/parent/purchases/{p['id']}/cancel")
    assert r.status_code == 200, r.text
    assert shop.points["11"] == 100
    msg = [c for c in parent.get("/api/device/rules", headers=ADAM).json()["commands"] if c["kind"] == "message"][-1]["arg"]
    assert "86 points are back" in msg


def test_not_enough_points_free_games_and_switched_off(parent, client, shop):
    setup(parent)
    r = ask(client, headers=BARRETT)
    assert r.status_code == 400 and r.json()["detail"] == "You need 86 points. You have 4."
    assert ask(client, "Brawlhalla", "steam:291550").status_code == 400          # free: nothing to pay
    assert ask(client, "Overwatch", "battlenet:Pro").status_code == 400          # no price the hub knows
    assert parent.get("/api/parent/requests").json() == []
    parent.put("/api/parent/skylight", json={"games_on": False})
    assert ask(client).status_code == 400
    # A plain ask still works.
    assert ask(client, points=0).status_code == 201


def test_rate_is_a_parent_setting_and_minecraft_has_a_price(parent, client, shop):
    setup(parent)
    d = parent.get("/api/parent/skylight").json()
    assert (d["games_on"], d["game_points"], d["game_dollars"]) == (True, 100, 35)
    parent.put("/api/parent/skylight", json={"game_points": 100, "game_dollars": 30})
    r = ask(client, "Minecraft", "minecraft:java")
    assert r.status_code == 201, r.text and r.json()["points"] == 100   # $29.99 at 100 per $30


def test_decline_or_plain_approve_takes_nothing(parent, client, shop):
    setup(parent)
    ask(client)
    rid = parent.get("/api/parent/requests").json()[0]["id"]
    parent.post(f"/api/parent/requests/{rid}", json={"approve": False, "reason": "Not yet"})
    assert shop.points["11"] == 100
    msg = [c for c in parent.get("/api/device/rules", headers=ADAM).json()["commands"] if c["kind"] == "message"][-1]["arg"]
    assert "Your 86 points weren't used" in msg
    assert parent.get("/api/device/rules", headers=ADAM).json()["points"]["balance"] == 100


def test_buy_refuses_when_his_points_ran_out_and_can_buy_without(parent, client, shop):
    setup(parent)
    ask(client)
    rid = parent.get("/api/parent/requests").json()[0]["id"]
    shop.points["11"] = 50          # spent in Skylight meanwhile
    r = parent.post("/api/parent/purchases", json={"kid_id": "adam", "ref": "steam:996770", "request_id": rid})
    assert r.status_code == 409 and "has 50 points now" in r.json()["detail"]
    assert parent.get("/api/parent/purchases").json()["open"] == []           # nothing changed
    r = parent.post("/api/parent/purchases", json={"kid_id": "adam", "ref": "steam:996770", "request_id": rid, "use_points": False})
    assert r.status_code == 201 and shop.points["11"] == 50 and r.json()["purchase"]["points"] == 0


def test_buy_changes_nothing_when_skylight_fails(parent, client, shop, monkeypatch):
    setup(parent)
    ask(client)
    rid = parent.get("/api/parent/requests").json()[0]["id"]

    async def down(*a, **k):
        raise skylight.SkylightError("Couldn't reach Skylight from the hub.")
    monkeypatch.setattr(skylight, "add_points", down)
    r = parent.post("/api/parent/purchases", json={"kid_id": "adam", "ref": "steam:996770", "request_id": rid})
    assert r.status_code == 400 and "Nothing was changed" in r.json()["detail"]
    assert parent.get("/api/parent/requests").json()[0]["id"] == rid and parent.get("/api/parent/purchases").json()["open"] == []


def test_search_and_shelves_show_the_points_price(parent, client, shop, monkeypatch):
    from app import main
    setup(parent)

    async def fake_search(q, db, kid_safe):
        return [{"appid": "996770", "name": "Moving Out", "image_url": "x", "esrb": "E", "adult": False, "type": "game", "price": "$29.99"}]
    monkeypatch.setattr(main, "steam_search", fake_search)
    db = main.get_db()
    db.x("INSERT INTO kv(key,value) VALUES('steam:996770', ?)", ('{"_at": 9e12, "app": {"price": "$29.99", "free": false}}',))
    hits = client.get("/api/device/games/search?q=moving", headers=ADAM).json()
    hit = next(h for h in hits if h["ref"] == "steam:996770")
    assert hit["points"] == {"points": 86, "price": "$29.99", "can_pay": True, "why": ""}
