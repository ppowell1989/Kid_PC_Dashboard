"""Phone alerts (push.py): what becomes an alert, who gets it, and what Apple is sent."""
import json

import pytest
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec

from tests.conftest import ADAM

TOKEN = "ab" * 32


def p8() -> str:
    k = ec.generate_private_key(ec.SECP256R1())
    return k.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()).decode()


def setup_phone(parent):
    from app import push
    from app.main import app
    db = app.state.db
    push.scan(db, __import__("app.config", fromlist=["get_settings"]).get_settings())   # takes the marks
    r = parent.put("/api/parent/push/key", json={"p8": p8(), "key_id": "ABCDE12345", "team_id": "TEAM123456"})
    assert r.status_code == 200, r.text
    r = parent.post("/api/parent/push/register", json={"token": TOKEN, "env": "sandbox", "bundle_id": "gg.example.kidspc", "name": "iPhone"})
    assert r.status_code == 200, r.text
    return db


def test_register_and_prefs(parent):
    setup_phone(parent)
    st = parent.get("/api/parent/push").json()
    assert st["configured"] and st["key_id"] == "ABCDE12345"
    (d,) = st["devices"]
    assert d["name"] == "Patrick's iPhone" and "requests" in d["cats"] and "chat" not in d["cats"]
    assert "p8" not in json.dumps(st)            # the key never goes back to a browser
    # Registering again (every app start) keeps one row and the phone's choices.
    parent.put(f"/api/parent/push/devices/{d['id']}", json={"cats": ["requests", "chat", "bogus"]})
    parent.post("/api/parent/push/register", json={"token": TOKEN.upper(), "env": "sandbox", "bundle_id": "gg.example.kidspc"})
    (d,) = parent.get("/api/parent/push").json()["devices"]
    assert d["cats"] == ["requests", "chat"]


def test_bad_key_refused(parent):
    r = parent.put("/api/parent/push/key", json={"p8": "-----BEGIN PRIVATE KEY-----\nnope" + "x" * 60, "key_id": "ABCDE12345", "team_id": "TEAM123456"})
    assert r.status_code == 422


def test_needs_parent(client):
    assert client.post("/api/parent/push/register", json={"token": TOKEN, "bundle_id": "a.b.c"}).status_code == 401


def test_what_becomes_an_alert(parent):
    from app import push
    from app.config import get_settings
    db = setup_phone(parent)
    s = get_settings()
    assert push.scan(db, s) == []
    parent.post("/api/device/requests", json={"kind": "time", "detail": "30", "note": "one more round"}, headers=ADAM)
    parent.post("/api/device/events", json=[{"kind": "pc_crash", "detail": "blue screen", "at": "2026-11-24T11:00:00"},
                                           {"kind": "game_started", "detail": "Minecraft", "at": "2026-11-24T11:01:00"}], headers=ADAM)
    alerts = push.scan(db, s)
    kinds = [(a["cat"], a["title"]) for a in alerts]
    assert ("requests", "Adam asks for 30 more minutes") in kinds
    assert any(c == "health" and t == "Adam's PC needs a look" for c, t in kinds)
    assert not any("Minecraft" in a["body"] for a in alerts)        # ordinary play isn't an alert
    req = next(a for a in alerts if a["cat"] == "requests")
    assert req["category"] == "REQUEST" and req["request_id"] and req["link"] == "#requests"
    assert push.scan(db, s) == []                                    # each thing alerts once
    body = push.payload(req, push.badge(db))
    assert body["aps"]["badge"] == 1 and body["aps"]["category"] == "REQUEST" and body["request_id"] == req["request_id"]


def test_delivery(parent, monkeypatch):
    from app import push
    from app.config import get_settings
    db = setup_phone(parent)
    sent = []

    class Resp:
        def __init__(self, code, body=None): self.status_code, self._b = code, body or {}
        def json(self): return self._b

    class Client:
        async def post(self, url, headers, content):
            sent.append((url, headers, json.loads(content)))
            return Resp(200) if len(sent) == 1 else Resp(410, {"reason": "Unregistered"})

    monkeypatch.setattr(push, "_http", lambda: Client())
    parent.post("/api/device/requests", json={"kind": "site", "detail": "lego.com"}, headers=ADAM)
    import asyncio
    n = asyncio.run(push.deliver(db, push.scan(db, get_settings())))
    assert n == 1
    url, headers, body = sent[0]
    assert url == f"https://api.sandbox.push.apple.com/3/device/{TOKEN}"
    assert headers["apns-topic"] == "gg.example.kidspc" and headers["authorization"].startswith("bearer ")
    assert body["aps"]["alert"]["title"] == "Adam asks to visit lego.com"
    # Apple says the app is gone: the phone is forgotten.
    parent.post("/api/device/requests", json={"kind": "site", "detail": "nasa.gov"}, headers=ADAM)
    asyncio.run(push.deliver(db, push.scan(db, get_settings())))
    assert parent.get("/api/parent/push").json()["devices"] == []


def test_phone_turned_off_category(parent, monkeypatch):
    from app import push
    from app.config import get_settings
    db = setup_phone(parent)
    (d,) = parent.get("/api/parent/push").json()["devices"]
    parent.put(f"/api/parent/push/devices/{d['id']}", json={"cats": ["health"]})
    calls = []

    class Client:
        async def post(self, *a, **k):
            calls.append(1)
    monkeypatch.setattr(push, "_http", lambda: Client())
    parent.post("/api/device/requests", json={"kind": "time", "detail": "15"}, headers=ADAM)
    import asyncio
    assert asyncio.run(push.deliver(db, push.scan(db, get_settings()))) == 0 and calls == []
