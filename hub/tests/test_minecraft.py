"""Minecraft as a store: its two editions through the Minecraft Launcher, approve = install, Sign in, search, buying."""
import os
import sqlite3
import tempfile

import pytest

from app import gamesearch, main
from app.db import DB

from .conftest import ADAM

BARRETT = {"Authorization": "Bearer tok-barrett"}


@pytest.fixture(autouse=True)
def no_stores(monkeypatch):
    async def none(*a, **k):
        return []
    async def no_gp(db):
        return None
    async def no_app(appid, db=None):
        return {}
    monkeypatch.setattr(main, "steam_store_search", none)
    monkeypatch.setattr(main, "steam_app", no_app)
    monkeypatch.setattr(gamesearch, "gamepass_catalogue", no_gp)


def test_approving_minecraft_gets_the_launcher_installed(parent):
    r = parent.post("/api/parent/games/from-search", json={"ref": "minecraft:java", "approved_for": ["adam"]})
    assert r.status_code == 201, r.text
    rules = parent.get("/api/device/rules", headers=ADAM).json()
    assert "minecraft" in rules["managed_apps"]
    g = next(g for g in rules["games"] if g["launcher"] == "minecraft")
    assert (g["title"], g["launch_ref"], g["rating"]) == ("Minecraft: Java Edition", "java", "E10+")
    assert [i["game_id"] for i in rules["installs"]] == [g["id"]]              # approve = install
    assert "minecraft" not in parent.get("/api/device/rules", headers=BARRETT).json()["managed_apps"]
    assert parent.post("/api/parent/kids/adam/commands", json={"kind": "install_app", "arg": "minecraft"}).status_code == 201


def test_only_the_two_editions_can_be_added(parent):
    gid = parent.post("/api/parent/games", json={"title": "", "launcher": "minecraft", "launch_ref": "Bedrock"}).json()["id"]
    g = next(g for g in parent.get("/api/parent/games").json() if g["id"] == gid)
    assert (g["title"], g["launch_ref"]) == ("Minecraft for Windows", "bedrock")   # canonical name and title
    assert parent.post("/api/parent/games", json={"title": "x", "launcher": "minecraft", "launch_ref": "dungeons"}).status_code == 400
    assert parent.post("/api/parent/games/from-search", json={"ref": "minecraft:legends"}).status_code == 400
    # The kid can ask for it by its exact edition.
    hits = parent.get("/api/device/games/search?q=minecraft bedrock", headers=ADAM).json()
    assert [h["ref"] for h in hits] == ["minecraft:bedrock"] and hits[0]["store"] == "Minecraft Launcher"
    assert parent.post("/api/device/requests", headers=ADAM, json={"kind": "game", "detail": "Minecraft", "ref": "minecraft:java"}).status_code == 201


def test_sign_in_button_and_install_words(parent):
    assert parent.post("/api/device/heartbeat", headers=ADAM, json={"signins": {"minecraft": False}}).status_code == 200
    kid = next(k for k in parent.get("/api/parent/overview").json()["kids"] if k["id"] == "adam")
    assert kid["signins"] == {"minecraft": False}
    assert parent.post("/api/parent/kids/adam/commands", json={"kind": "open_signin", "arg": "minecraft"}).status_code == 201

    gid = parent.post("/api/parent/games/from-search", json={"ref": "minecraft:java", "approved_for": ["adam"]}).json()["id"]
    parent.post("/api/device/heartbeat", headers=ADAM, json={"games": {str(gid): {"state": "needs_signin", "detail": "sign in", "retry": 0,
                                                                                  "stage": "Needs Minecraft sign-in"}}})
    pc = next(k for k in parent.get("/api/parent/installs").json()["pcs"] if k["id"] == "adam")
    row = next(g for g in pc["games"] if g["game_id"] == gid)
    assert row["plain"]["fix"] == "signin" and "the Minecraft Launcher" in row["plain"]["text"] + row["plain"]["label"]
    parent.post("/api/device/heartbeat", headers=ADAM, json={"games": {str(gid): {"state": "installed", "retry": 0}}})
    pc = next(k for k in parent.get("/api/parent/installs").json()["pcs"] if k["id"] == "adam")
    assert not next(g for g in pc["games"] if g["game_id"] == gid)["plain"]["can_remove"]   # his worlds live with the game


def test_buying_minecraft_points_at_minecraft_net(parent):
    gid = parent.post("/api/parent/games/from-search", json={"ref": "minecraft:java", "approved_for": ["adam"]}).json()["id"]
    g = parent.get(f"/api/parent/buy/adam/{gid}").json()["guide"]
    assert g["url"].startswith("https://www.minecraft.net/") and g["store"] == "Minecraft"
    assert any("Java & Bedrock" in s for s in g["steps"])


def test_search_merges_minecraft_for_windows_with_game_pass():
    xbox = [{"id": "9NBLGGH4R315", "title": "Minecraft for Windows", "image_url": "https://x/mc.jpg", "esrb": "E10+"}]
    rows = gamesearch.merge("minecraft", [], [], xbox, True, {}, minecraft=gamesearch.minecraft_search("minecraft"))
    assert [r["title"] for r in rows] == ["Minecraft: Java Edition", "Minecraft for Windows"]
    assert [p["platform"] for p in rows[1]["platforms"]] == ["minecraft", "xbox"] and rows[1]["image_url"]


def test_an_older_hub_database_learns_minecraft():
    for old_list in ("'steam','battlenet','gamepass','direct'", "'steam','battlenet','gamepass','direct','epic'"):
        path = os.path.join(tempfile.mkdtemp(), "hub.db")
        old = sqlite3.connect(path)
        old.executescript(f"""
            CREATE TABLE games (id INTEGER PRIMARY KEY, title TEXT NOT NULL,
                launcher TEXT NOT NULL CHECK (launcher IN ({old_list})),
                launch_ref TEXT NOT NULL, rating TEXT DEFAULT '', image_url TEXT DEFAULT '');
            INSERT INTO games(title,launcher,launch_ref) VALUES('Portal 2','steam','620');
        """)
        old.commit()
        old.close()
        db = DB(path)
        db.x("INSERT INTO games(title,launcher,launch_ref) VALUES('Minecraft: Java Edition','minecraft','java')")
        db.x("INSERT INTO games(title,launcher,launch_ref) VALUES('Fortnite','epic','Fortnite')")
        with pytest.raises(sqlite3.IntegrityError):
            db.x("INSERT INTO games(title,launcher,launch_ref) VALUES('x','origin','y')")
        DB(path)


def test_bedrock_comes_from_the_microsoft_store_not_the_old_launcher(parent):
    gid = parent.post("/api/parent/games/from-search", json={"ref": "minecraft:bedrock", "approved_for": ["adam"]}).json()["id"]
    managed = parent.get("/api/device/rules", headers=ADAM).json()["managed_apps"]
    assert "gamingservices" in managed and "minecraft" not in managed   # Mojang's MSI launcher can't start Bedrock
    assert parent.post("/api/parent/kids/adam/commands", json={"kind": "install_app", "arg": "gamingservices"}).status_code == 201
    # The PC is putting Gaming Services on first: the PCs page says so, by its own name.
    parent.post("/api/device/heartbeat", headers=ADAM, json={"apps": {"gamingservices": {"state": "installing", "detail": ""}}})
    pc = next(k for k in parent.get("/api/parent/installs").json()["pcs"] if k["id"] == "adam")
    row = next(g for g in pc["games"] if g["game_id"] == gid)
    assert row["plain"]["label"] == "Setting up Xbox Gaming Services", row["plain"]
    assert [a["app"] for a in pc["launchers"]] == ["gamingservices"]
    # Java too: then the launcher comes as well.
    parent.post("/api/parent/games/from-search", json={"ref": "minecraft:java", "approved_for": ["adam"]})
    assert {"gamingservices", "minecraft"} <= set(parent.get("/api/device/rules", headers=ADAM).json()["managed_apps"])


def test_xbox_app_comes_with_minecraft_and_opens_for_sign_in(parent):
    parent.post("/api/parent/games/from-search", json={"ref": "minecraft:bedrock", "approved_for": ["adam"]})
    assert "xbox" in parent.get("/api/device/rules", headers=ADAM).json()["managed_apps"]
    assert parent.post("/api/parent/kids/adam/commands", json={"kind": "install_app", "arg": "xbox"}).status_code == 201
    assert parent.post("/api/parent/kids/adam/commands", json={"kind": "open_signin", "arg": "xbox"}).status_code == 201
    parent.post("/api/device/heartbeat", headers=ADAM, json={"apps": {"xbox": {"state": "installed", "detail": ""}}})
    pc = next(k for k in parent.get("/api/parent/installs").json()["pcs"] if k["id"] == "adam")
    assert "xbox" in [a["app"] for a in pc["launchers"]]


def test_gaming_services_waiting_for_sign_in_is_said_plainly():
    from app.installs import plain
    row = {"launcher": "minecraft", "launch_ref": "bedrock", "install": True, "state": "waiting"}
    said = plain(row, "Adam", True, {"state": "installing", "detail": "Xbox Gaming Services is on the PC. Windows switches it on the next time the kid signs in."})
    assert said["label"] == "Setting up Xbox Gaming Services" and "next time Adam signs in" in said["text"]
    said = plain(row, "Adam", True, {"state": "installing", "detail": ""})
    assert "is being put on" in said["text"]


def test_desktop_mode_command(parent):
    assert parent.post("/api/parent/kids/adam/commands", json={"kind": "desktop", "arg": "30"}).status_code == 201
    assert parent.post("/api/parent/kids/adam/commands", json={"kind": "desktop", "arg": "off"}).status_code == 201
    assert parent.post("/api/parent/kids/adam/commands", json={"kind": "desktop", "arg": "999"}).status_code == 422
