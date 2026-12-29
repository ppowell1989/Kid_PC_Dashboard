"""Calls that ring, one link per friend, and alerts to a friend's closed page."""
import base64
import json

import pytest

from app import calls, chat, friends, webpush
from tests.conftest import ADAM

BARRETT = {"Authorization": "Bearer tok-barrett"}
KEYS = {"p256dh": "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4", "auth": "BTBZMqHH6r4Tts7J_aSIgg"}


def invite(parent, *kids, name="Michael"):
    return parent.post("/api/parent/invites", json={"kid_ids": list(kids), "friend_name": name}).json()["code"]


def news(c, who=ADAM, room=""):
    return c.get("/api/device/calls", params={"room": room}, headers=who).json()


def live(c, code, **q):
    return c.get(f"/join/{code}/live", params=q).json()


@pytest.fixture
def sent(monkeypatch):
    """What went to the push services, without a network and in order."""
    out = []

    class Now:
        def submit(self, f, *a):
            f(*a)
    monkeypatch.setattr(webpush, "_pool", Now())
    monkeypatch.setattr(webpush, "encrypt", lambda data, *a: data)
    monkeypatch.setattr(webpush, "_post", lambda url, headers, body: out.append((url, headers, json.loads(body))) or 201)
    return out


# ------------------------------------------------------------------ one link per friend

def test_one_link_reaches_both_brothers(parent):
    code = invite(parent, "adam", "barrett")
    page = parent.get(f"/join/{code}/chat").json()
    assert page["kid_name"] == "Adam & Barrett" and [c["title"] for c in page["convs"]] == ["Adam", "Barrett"]
    a, b = (c["id"] for c in page["convs"])
    parent.post(f"/join/{code}/chat", json={"text": "hi Barrett", "conv": b})
    assert parent.get(f"/api/device/chat?conv={b}", headers=BARRETT).json()[0]["text"] == "hi Barrett"
    assert parent.get(f"/api/device/chat?conv={b}", headers=ADAM).status_code == 404   # each brother keeps his own chat
    assert parent.get(f"/api/device/chat?conv={a}", headers=ADAM).json() == []
    assert parent.post(f"/api/voice/join/{code}?kid=barrett").json()["room"] == "room-barrett"
    assert parent.post(f"/api/voice/join/{code}?kid=nobody").status_code == 404
    # Parents see one link, however many kids.
    assert len({i["link"] for i in parent.get("/api/parent/invites").json()}) == 1


def test_old_separate_links_become_one_friend(parent):
    db = parent.app.state.db
    for code, kid, name, revoked in (("m-adam", "adam", "Michael", 0), ("m-barrett", "barrett", "michael ", 0), ("d-adam", "adam", "Daniel", 0),
                                     ("d2-adam", "adam", "Daniel", 0), ("x", "barrett", "Daniel", 1)):
        db.x("INSERT INTO invites(code,kid_id,friend_name,revoked) VALUES(?,?,?,?)", (code, kid, name, revoked))
    friends.adopt(db)
    friends.adopt(db)   # every start runs it
    for link in ("m-adam", "m-barrett"):   # both links they already have keep working, and open the same page
        assert [k["name"] for k in live(parent, link)["kids"]] == ["Adam", "Barrett"]
    # Two Daniels for the same kid stay two people, and a revoked link stays dead.
    assert [k["name"] for k in live(parent, "d-adam")["kids"]] == ["Adam"]
    assert db.one("SELECT COUNT(DISTINCT person) n FROM invites WHERE friend_name='Daniel' AND revoked=0")["n"] == 2
    assert parent.get("/join/x").status_code == 404
    # Revoking the friend ends both links.
    parent.delete("/api/parent/invites/m-barrett")
    assert [parent.get(f"/join/{c}").status_code for c in ("m-adam", "m-barrett", "d-adam")] == [404, 404, 200]


def test_a_parent_picks_which_kids_a_friend_has(parent):
    code = invite(parent, "adam")
    conv = parent.get(f"/join/{code}/chat").json()["conv"]
    parent.post(f"/join/{code}/chat", json={"text": "hey"})
    assert parent.put(f"/api/parent/invites/{code}/kids", json={"kid_ids": ["barrett"]}).json() == {"kid_ids": ["barrett"]}
    assert [k["name"] for k in live(parent, code)["kids"]] == ["Barrett"]      # same link, though Adam was the first on it
    assert parent.get(f"/api/device/chat?conv={conv}", headers=ADAM).status_code == 404
    parent.put(f"/api/parent/invites/{code}/kids", json={"kid_ids": ["adam", "barrett"]})
    assert parent.get(f"/api/device/chat?conv={conv}", headers=ADAM).json()[0]["text"] == "hey"   # back, with his chat
    assert parent.put(f"/api/parent/invites/{code}/kids", json={"kid_ids": []}).status_code == 422
    assert parent.put(f"/api/parent/invites/{code}/kids", json={"kid_ids": ["zed"]}).status_code == 404


def test_a_friend_added_to_the_other_brothers_chat(parent):
    m, d = invite(parent, "adam", "barrett"), invite(parent, "barrett", name="Daniel")
    dconv = chat.friend_conv(d)
    parent.post(f"/join/{d}/chat", json={"text": "before"})
    parent.post(f"/api/parent/chats/{dconv}/members", json={"kind": "friend", "who": m})
    parent.post(f"/join/{d}/chat", json={"text": "after"})
    assert [x["text"] for x in parent.get(f"/join/{m}/chat?conv={dconv}").json()["messages"]] == ["after"]


# ------------------------------------------------------------------ ringing

def test_friend_calls_and_the_kid_answers(parent):
    code = invite(parent, "adam", "barrett")
    assert news(parent)["incoming"] is None
    c = parent.post(f"/join/{code}/call", json={"kid": "adam"}).json()
    assert c["state"] == "ringing"
    assert news(parent)["incoming"] == {"id": c["id"], "name": "Michael", "family": False}
    assert news(parent, BARRETT)["incoming"] is None
    assert parent.post(f"/api/device/call/{c['id']}/answer", headers=BARRETT).status_code == 404
    a = parent.post(f"/api/device/call/{c['id']}/answer", headers=ADAM).json()
    assert a["state"] == "answered" and a["room"] == "room-adam"
    assert parent.get(f"/api/device/voice-token?call={c['id']}", headers=ADAM).json()["room"] == "room-adam"
    assert parent.get(f"/api/device/voice-token?call={c['id']}", headers=BARRETT).status_code == 404
    assert live(parent, code)["outgoing"]["state"] == "answered" and news(parent)["incoming"] is None


def test_kid_calls_a_friend_who_says_not_now(parent):
    code = invite(parent, "adam")
    to = news(parent)["friends"][0]
    assert to["name"] == "Michael" and to["state"] == "away" and code not in json.dumps(to)
    live(parent, code, focus=1)
    assert news(parent)["friends"][0]["state"] == "here"
    c = parent.post("/api/device/call", headers=ADAM, json={"to": to["id"]}).json()
    assert live(parent, code)["incoming"] == {"id": c["id"], "name": "Adam", "kid": "adam"}
    parent.post(f"/join/{code}/call/{c['id']}/decline")
    assert news(parent)["outgoing"][0]["state"] == "declined" and live(parent, code)["incoming"] is None
    assert parent.post("/api/device/call", headers=BARRETT, json={"to": to["id"]}).status_code == 404   # not his friend


def test_nobody_answers_and_it_becomes_a_missed_call(parent, monkeypatch):
    code = invite(parent, "adam")
    news(parent)
    c = parent.post(f"/join/{code}/call", json={"kid": "adam"}).json()
    monkeypatch.setattr(calls, "RING_SECONDS", -1)
    assert news(parent)["incoming"] is None
    monkeypatch.setattr(calls, "RING_SECONDS", 45)
    assert live(parent, code)["outgoing"]["state"] == "missed"
    conv = chat.friend_conv(code)
    row = next(x for x in parent.get("/api/device/chats", headers=ADAM).json()["convs"] if x["id"] == conv)
    assert (row["last_from"], row["last_text"]) == ("Michael", "Missed call")
    r = parent.post(f"/api/device/call/{c['id']}/answer", headers=ADAM)
    assert r.status_code == 404 and "hung up" in r.json()["detail"]
    # Written once, and the parents can see it too.
    assert [m["text"] for m in parent.get(f"/api/parent/chats/{conv}").json()] == ["Missed call"]


def test_hanging_up_first_is_a_missed_call_too(parent):
    code = invite(parent, "adam")
    conv = news(parent)["friends"][0]["id"]
    c = parent.post("/api/device/call", headers=ADAM, json={"to": conv}).json()
    assert parent.post(f"/join/{code}/call/{c['id']}/cancel").json()["state"] == "ringing"   # only the caller can hang it up
    parent.post(f"/api/device/call/{c['id']}/cancel", headers=ADAM)
    msgs = parent.get(f"/join/{code}/chat").json()["messages"]
    assert [(m["sender"], m["text"], m["mine"]) for m in msgs] == [("Adam", "Missed call", False)]


def test_a_pc_that_is_off_or_locked_never_rings(parent):
    code = invite(parent, "adam")
    assert live(parent, code)["kids"][0]["can"] is False
    assert parent.post(f"/join/{code}/call", json={"kid": "adam"}).json()["state"] == "off"
    parent.post("/api/parent/kids/adam/pause", json={"paused": True})
    news(parent)
    assert live(parent, code)["kids"][0]["can"] is False
    assert parent.post(f"/join/{code}/call", json={"kid": "adam"}).json()["state"] == "off"
    assert news(parent)["incoming"] is None
    assert parent.post("/api/device/call", headers=ADAM, json={"to": chat.friend_conv(code)}).status_code == 403


def test_calling_each_other_at_once_connects(parent):
    code = invite(parent, "adam")
    conv = news(parent)["friends"][0]["id"]
    a = parent.post(f"/join/{code}/call", json={"kid": "adam"}).json()
    b = parent.post("/api/device/call", headers=ADAM, json={"to": conv}).json()
    assert b["id"] == a["id"] and b["state"] == "answered" and b["name"] == "Michael"


def test_no_ringing_when_they_are_already_in_the_room(parent):
    code = invite(parent, "adam")
    news(parent, room="room-adam")
    assert live(parent, code)["kids"][0]["talking"]
    assert parent.post(f"/join/{code}/call", json={"kid": "adam"}).json()["state"] == "answered"


def test_barrett_joins_adams_call_with_the_friend_they_share(parent):
    code, sam = invite(parent, "adam", "barrett"), invite(parent, "adam", name="Sam")
    news(parent, room="room-adam")
    live(parent, code, room="adam")
    f = news(parent, BARRETT)["friends"][0]
    assert f["state"] == "talking" and f["with"] == "Adam"
    c = parent.post("/api/device/call", headers=BARRETT, json={"to": f["id"]}).json()
    assert c["state"] == "answered" and c["room"] == "room-adam"
    assert parent.get(f"/api/device/voice-token?call={c['id']}", headers=BARRETT).json()["room"] == "room-adam"
    # Somebody who isn't Barrett's friend is in there: then he doesn't get in, and Michael rings for his own room.
    live(parent, sam, room="adam")
    assert news(parent, BARRETT)["friends"][0]["state"] == "here"
    assert parent.post("/api/device/call", headers=BARRETT, json={"to": f["id"]}).json()["room"] == "room-barrett"


def test_brothers_ring_each_other(parent):
    parent.put("/api/parent/family", json={"voice": True})
    assert parent.post("/api/device/call", headers=ADAM, json={"to": "kid:barrett"}).status_code == 403   # his PC is off
    news(parent, BARRETT)
    c = parent.post("/api/device/call", headers=ADAM, json={"to": "kid:barrett"}).json()
    assert news(parent, BARRETT)["incoming"] == {"id": c["id"], "name": "Adam", "family": True}
    assert parent.post(f"/api/device/call/{c['id']}/answer", headers=BARRETT).json()["room"] == "family-room"
    parent.put("/api/parent/family", json={"voice": False})
    assert parent.get(f"/api/device/voice-token?call={c['id']}", headers=BARRETT).status_code == 403
    assert parent.post("/api/device/call", headers=ADAM, json={"to": "kid:barrett"}).status_code == 403


def test_a_friend_cannot_ring_all_day(parent):
    code = invite(parent, "adam")
    news(parent)
    codes = []
    for _ in range(8):
        r = parent.post(f"/join/{code}/call", json={"kid": "adam"})
        codes.append(r.status_code)
        if r.status_code == 201:
            parent.post(f"/join/{code}/call/{r.json()['id']}/cancel")
    assert codes == [201] * 6 + [429] * 2


# ------------------------------------------------------------------ alerts

def on(parent, code, endpoint="https://fcm.googleapis.com/fcm/send/abc"):
    return parent.post(f"/join/{code}/alerts", json={"endpoint": endpoint, "keys": KEYS})


def test_encryption_matches_the_standards_own_example():
    from cryptography.hazmat.primitives.asymmetric import ec
    priv = ec.derive_private_key(int.from_bytes(webpush.unb64("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw")), ec.SECP256R1())
    got = webpush.encrypt(b"When I grow up, I want to be a watermelon", KEYS["p256dh"], KEYS["auth"], priv, webpush.unb64("DGv6ra1nlYgDCS1FRnbzlw"))
    assert webpush.b64(got) == ("DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_"
                                "yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN")   # RFC 8291, section 5


def test_alerts_only_go_to_real_push_services(parent):
    code = invite(parent, "adam")
    for bad in ("http://fcm.googleapis.com/x/abcdefgh", "https://192.168.4.54/api/parent/x", "https://evil.example/fcm.googleapis.com",
                "https://fcm.googleapis.com.evil.example/xx", "https://fcm.googleapis.com:8088/xxxxxxx", "https://a@fcm.googleapis.com/xxxxxxx"):
        assert on(parent, code, bad).status_code == 422, bad
    for ok in ("https://web.push.apple.com/QOxyz-abc", "https://wns2-by3p.notify.windows.com/w/?token=x", "https://updates.push.services.mozilla.com/wpush/v2/x"):
        assert on(parent, code, ok).status_code == 201, ok
    assert parent.post(f"/join/{code}/alerts", json={"endpoint": "https://web.push.apple.com/abcdefgh", "keys": {**KEYS, "p256dh": "A" * 87}}).status_code == 422


def test_a_call_and_a_message_reach_a_closed_page(parent, sent):
    code = invite(parent, "adam")
    conv = chat.friend_conv(code)
    on(parent, code)
    assert news(parent)["friends"][0]["state"] == "alerts"
    c = parent.post("/api/device/call", headers=ADAM, json={"to": conv}).json()
    url, headers, d = sent[-1]
    assert url.endswith("/abc") and headers["ttl"] == "45" and headers["authorization"].startswith("vapid t=")
    assert d["title"] == "Adam is calling" and d["url"] == f"/join/{code}#call-{c['id']}" and d["call"] == c["id"]
    claims = json.loads(base64.urlsafe_b64decode(headers["authorization"].split("t=")[1].split(".")[1] + "=="))
    assert claims["aud"] == "https://fcm.googleapis.com" and "@" not in claims["sub"]
    parent.post(f"/api/device/call/{c['id']}/cancel", headers=ADAM)
    assert sent[-1][2]["title"] == "Missed call from Adam" and sent[-1][2]["tag"] == d["tag"]   # takes the ringing one's place
    parent.post("/api/device/chat", headers=ADAM, json={"conv": conv, "text": "play at 4?"})
    assert (sent[-1][2]["title"], sent[-1][2]["body"]) == ("Adam", "play at 4?") and len(sent) == 3
    # Not for what the friend wrote, not while the page is in front of them, not for chats they aren't in.
    parent.post(f"/join/{code}/chat", json={"text": "yes"})
    live(parent, code, focus=1)
    parent.post("/api/device/chat", headers=ADAM, json={"conv": conv, "text": "ok"})
    calls.reset_for_tests()
    parent.post("/api/device/chat", headers=ADAM, json={"conv": "kids", "text": "secret"})
    parent.post("/api/device/chat", headers=ADAM, json={"conv": "family", "text": "secret"})
    assert len(sent) == 3
    parent.delete(f"/api/parent/invites/{code}")
    assert parent.app.state.db.q("SELECT * FROM friend_alerts") == []


def test_grandma_hears_about_her_group_and_a_dead_phone_is_forgotten(parent, sent, monkeypatch):
    gran = parent.post("/api/parent/relatives", json={"name": "Grandma"}).json()["code"]
    g = parent.post("/api/parent/groups", json={"name": "Family fun", "members": [{"kind": "kid", "who": "adam"}, {"kind": "relative", "who": gran}]}).json()
    on(parent, gran)
    assert live(parent, gran)["kids"] == [] and live(parent, gran)["relative"]
    parent.post("/api/device/chat", headers=ADAM, json={"conv": g["id"], "text": "hi grandma"})
    assert sent[-1][2]["title"] == "Adam in Family fun"
    monkeypatch.setattr(webpush, "_post", lambda *a: 410)
    parent.post("/api/device/chat", headers=ADAM, json={"conv": g["id"], "text": "hello?"})
    assert not webpush.has_alerts(parent.app.state.db, gran)


def test_page_files_are_reachable_from_outside(parent):
    code = invite(parent, "adam", "barrett")
    out = {"cf-connecting-ip": "8.8.8.8"}
    m = parent.get(f"/join/{code}/app.webmanifest", headers=out).json()
    assert m["start_url"] == f"/join/{code}" and m["name"] == "Chat with Adam & Barrett"
    for path in ("/join/sw.js", "/join/livekit.js", "/join/icon-192.png", f"/join/{code}", f"/join/{code}/live"):
        assert parent.get(path, headers=out).status_code == 200, path
    assert f"/join/{code}/app.webmanifest" in parent.get(f"/join/{code}").text
    assert parent.get("/api/device/calls", headers={**out, **ADAM}).status_code == 403


# ------------------------------------------------------------------ one call that people are added to

def brothers_talking(parent):
    news(parent, BARRETT)
    c = parent.post("/api/device/call", headers=ADAM, json={"to": "kid:barrett"}).json()
    parent.post(f"/api/device/call/{c['id']}/answer", headers=BARRETT)
    news(parent, room="family-room")
    news(parent, BARRETT, room="family-room")


def test_a_kid_calls_a_friend_into_the_brothers_call(parent):
    code = invite(parent, "adam", "barrett")
    brothers_talking(parent)
    c = parent.post("/api/device/call", headers=ADAM, json={"to": chat.friend_conv(code)}).json()
    assert c["state"] == "ringing" and c["room"] == "family-room"
    assert parent.get(f"/api/device/voice-token?call={c['id']}", headers=ADAM).json()["room"] == "family-room"   # Adam stays where he is
    assert parent.post(f"/join/{code}/call/{c['id']}/answer").json()["kid"] == "adam"
    assert parent.post(f"/api/voice/join/{code}?kid=adam").json()["room"] == "family-room"
    live(parent, code, room="adam")
    for who in (ADAM, BARRETT):
        assert news(parent, who, room="family-room")["friends"][0]["state"] == "talking"
    # Barrett drops out and comes back with one press, either way.
    news(parent, BARRETT)
    f = news(parent, BARRETT)["friends"][0]
    assert f["state"] == "talking" and f["with"] == "Adam"
    for to in (f["id"], "kid:adam"):
        c = parent.post("/api/device/call", headers=BARRETT, json={"to": to}).json()
        assert c["state"] == "answered" and c["room"] == "family-room"


def test_a_friend_who_calls_rings_before_hearing_the_brothers(parent):
    code = invite(parent, "adam", "barrett")
    brothers_talking(parent)
    assert live(parent, code)["kids"][0]["talking"] is False
    c = parent.post(f"/join/{code}/call", json={"kid": "adam"}).json()
    assert c["state"] == "ringing" and c["wait"]
    live(parent, code, room="adam")   # an older page says it is in already
    assert parent.post(f"/api/voice/join/{code}?kid=adam").status_code == 409
    assert news(parent, room="family-room")["friends"][0]["state"] == "here"
    assert parent.post(f"/api/device/call/{c['id']}/answer", headers=ADAM).json()["room"] == "family-room"
    assert parent.post(f"/api/voice/join/{code}?kid=adam").json()["room"] == "family-room"


def test_a_friend_and_a_kid_who_dont_know_each_other_never_share_a_call(parent):
    sam = invite(parent, "adam", name="Sam")
    brothers_talking(parent)
    r = parent.post("/api/device/call", headers=ADAM, json={"to": chat.friend_conv(sam)})
    assert r.status_code == 403 and "Sam isn't on Barrett's list" in r.json()["detail"]
    assert parent.post(f"/join/{sam}/call", json={"kid": "adam"}).json()["state"] == "off"
    # Adam alone with Sam: Barrett can't be rung into it, and can't walk in.
    news(parent, BARRETT)
    news(parent, room="room-adam")
    live(parent, sam, room="adam")
    for who, to in ((ADAM, "kid:barrett"), (BARRETT, "kid:adam")):
        r = parent.post("/api/device/call", headers=who, json={"to": to})
        assert r.status_code == 403 and "Sam isn't on Barrett's list" in r.json()["detail"]


def test_someone_who_came_in_while_it_rang_still_counts(parent):
    sam = invite(parent, "adam", name="Sam")
    news(parent, room="room-adam")
    news(parent, BARRETT)
    c = parent.post("/api/device/call", headers=ADAM, json={"to": "kid:barrett"}).json()
    assert c["room"] == "room-adam"
    live(parent, sam, room="adam")
    parent.post(f"/api/device/call/{c['id']}/answer", headers=BARRETT)
    assert parent.get(f"/api/device/voice-token?call={c['id']}", headers=BARRETT).status_code == 403


def test_a_parent_joins_the_call(parent, client):
    code = invite(parent, "adam", "barrett")
    assert parent.get("/api/parent/family").json()["calls"] == []
    assert parent.post("/api/parent/call", json={"kid": "adam"}).status_code == 404
    brothers_talking(parent)
    c = parent.post(f"/join/{code}/call", json={"kid": "adam"}).json()
    parent.post(f"/api/device/call/{c['id']}/answer", headers=ADAM)
    live(parent, code, room="adam")
    assert parent.get("/api/parent/family").json()["calls"] == [{"kid": "adam", "names": ["Adam", "Barrett", "Michael"]}]
    link = parent.post("/api/parent/call", json={"kid": "adam"}).json()["link"]
    assert link.startswith("http://hub/join/parent/")
    path = link.removeprefix("http://hub")
    parent.cookies.clear()   # the page is on another address, where nobody is signed in
    assert "kids' call" in parent.get(path).text
    import jwt
    claims = jwt.decode(parent.post(f"{path}/token").json()["token"], options={"verify_signature": False})
    assert claims["name"] == "Patrick" and claims["video"]["room"] == "family-room"
    assert parent.post("/join/parent/nope/token").status_code == 404
    assert parent.post("/api/parent/call", json={"kid": "adam"}).status_code == 401
    calls._passes[path.rsplit("/", 1)[1]]["until"] = 0
    assert parent.post(f"{path}/token").status_code == 404


def test_revoking_a_friend_takes_them_out_of_any_call(parent, monkeypatch):
    from app import main
    out = []
    monkeypatch.setattr(main, "_kick", lambda settings, identity, rooms: out.append(rooms))
    code = invite(parent, "adam", "barrett")
    parent.delete(f"/api/parent/invites/{code}")
    assert set(out[0]) == {"family-room", "room-adam", "room-barrett"}
