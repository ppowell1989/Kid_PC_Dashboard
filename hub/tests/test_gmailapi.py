"""Each kid's own Gmail through Google sign-in: client setup, the paste-back sign-in, reading codes, unlinking."""
import base64
import json
from urllib.parse import parse_qs, urlparse

import httpx
import pytest

from app import gmailapi, mailcodes
from tests.test_mailcodes import BATTLENET, STEAM, raw

CLIENT = {"installed": {"client_id": "123-abc.apps.googleusercontent.com", "client_secret": "GOCSPX-secret",
                        "redirect_uris": ["http://localhost"]}}


class FakeGoogle:
    def __init__(self):
        self.inbox = {"m1": raw("adam.martin.powell@gmail.com", "Your Steam account: Access from new web or mobile device", STEAM,
                                "Steam <noreply@steampowered.com>", mid="<s1@x>")}
        self.calls, self.refresh_ok, self.revoked = [], True, []

    def __call__(self, req: httpx.Request) -> httpx.Response:
        self.calls.append(f"{req.method} {req.url.path}")
        if req.url.path == "/token":
            f = parse_qs(req.content.decode())
            assert f["client_secret"] == ["GOCSPX-secret"]
            if f["grant_type"] == ["authorization_code"]:
                assert f["code"] == ["4/good"] and f["code_verifier"][0]
                return httpx.Response(200, json={"access_token": "at1", "refresh_token": "rt1", "expires_in": 3599, "scope": gmailapi.SCOPE})
            if not self.refresh_ok:
                return httpx.Response(400, json={"error": "invalid_grant", "error_description": "Token has been expired or revoked."})
            return httpx.Response(200, json={"access_token": "at2", "expires_in": 3599})
        if req.url.path == "/revoke":
            self.revoked.append(parse_qs(req.content.decode())["token"][0])
            return httpx.Response(200)
        assert req.headers["authorization"].startswith("Bearer at")
        if req.url.path.endswith("/profile"):
            return httpx.Response(200, json={"emailAddress": "Adam.Martin.Powell@gmail.com"})
        if req.url.path.endswith("/messages"):
            assert req.url.params["q"] == gmailapi.LOOK_BACK
            return httpx.Response(200, json={"messages": [{"id": i} for i in reversed(list(self.inbox))]})
        mid = req.url.path.rsplit("/", 1)[1]
        return httpx.Response(200, json={"id": mid, "raw": base64.urlsafe_b64encode(self.inbox[mid]).decode()})


@pytest.fixture
def google(monkeypatch):
    g = FakeGoogle()
    real = httpx.AsyncClient
    monkeypatch.setattr(gmailapi.httpx, "AsyncClient", lambda **kw: real(transport=httpx.MockTransport(g), **kw))
    monkeypatch.setattr(mailcodes, "FRESH_SECONDS", 0)
    return g


def connect(parent, kid="adam", code="4/good"):
    url = parent.post(f"/api/parent/gmail/{kid}/start").json()["url"]
    q = parse_qs(urlparse(url).query)
    assert q["scope"] == [gmailapi.SCOPE] and q["redirect_uri"] == ["http://localhost"] and q["access_type"] == ["offline"]
    back = f"http://localhost/?state={q['state'][0]}&code={code}&scope={gmailapi.SCOPE}"
    return parent.post("/api/parent/gmail/finish", json={"url": back})


def test_client_setup(parent, google):
    assert parent.post("/api/parent/gmail/adam/start").status_code == 400          # no client yet
    assert parent.put("/api/parent/gmail/client", json={"text": "not a client at all"}).status_code == 400
    d = parent.put("/api/parent/gmail/client", json={"text": json.dumps(CLIENT)}).json()
    assert d["client"] and "secret" not in json.dumps(d)
    d = parent.put("/api/parent/gmail/client", json={"text": "123-abc.apps.googleusercontent.com GOCSPX-secret"}).json()
    assert d["client_id"] == "123-abc.apps.googleusercontent.com"


def test_connect_reads_his_codes(parent, google):
    parent.put("/api/parent/gmail/client", json={"text": json.dumps(CLIENT)})
    r = connect(parent)
    assert r.status_code == 200, r.text
    assert r.json()["email"] == "adam.martin.powell@gmail.com"
    assert r.json()["gmail"]["kids"]["adam"]["email"] == "adam.martin.powell@gmail.com"
    msgs = parent.get("/api/parent/mail").json()["messages"]
    assert [(m["kid_id"], m["code"]) for m in msgs] == [("adam", "F7K2Q")]
    # nothing secret goes to the dashboard
    assert "rt1" not in json.dumps(parent.get("/api/parent/mail").json())
    # a new email arrives; the old one isn't fetched again
    google.inbox["m2"] = raw("adam.martin.powell@gmail.com", "Battle.net Account Verification", BATTLENET, mid="<b2@x>")
    google.calls.clear()
    parent.get("/api/parent/mail")
    assert "GET /gmail/v1/users/me/messages/m1" not in google.calls
    assert {m["code"] for m in parent.get("/api/parent/mail?kid_id=adam").json()["messages"]} == {"F7K2Q", "RJ6VBV"}


def test_paste_mistakes(parent, google):
    parent.put("/api/parent/gmail/client", json={"text": json.dumps(CLIENT)})
    assert parent.post("/api/parent/gmail/finish", json={"url": "http://localhost/?nothing=here"}).status_code == 400
    r = parent.post("/api/parent/gmail/finish", json={"url": "http://localhost/?error=access_denied&state=x"})
    assert r.status_code == 400 and "Family Link" in r.json()["detail"]
    r = parent.post("/api/parent/gmail/finish", json={"url": "http://localhost/?state=unknown&code=4/good"})
    assert r.status_code == 400 and "Connect again" in r.json()["detail"]


def test_expired_sign_in_shows_and_unlink_revokes(parent, google):
    parent.put("/api/parent/gmail/client", json={"text": json.dumps(CLIENT)})
    connect(parent)
    from app.main import app
    cfg = gmailapi.load(app.state.db)
    cfg["kids"]["adam"]["expires_at"] = 0
    gmailapi.save(app.state.db, cfg)
    google.refresh_ok = False
    d = parent.get("/api/parent/mail").json()
    assert "Connect again" in d["gmail"]["kids"]["adam"]["error"]
    assert parent.delete("/api/parent/gmail/adam").json()["kids"] == {}
    assert google.revoked == ["rt1"]
    assert parent.get("/api/parent/mail").json()["messages"]      # his emails stay until History clears them


def test_new_client_drops_old_sign_ins(parent, google):
    parent.put("/api/parent/gmail/client", json={"text": json.dumps(CLIENT)})
    connect(parent)
    d = parent.put("/api/parent/gmail/client", json={"text": "999-other.apps.googleusercontent.com GOCSPX-x"}).json()
    assert d["kids"] == {}
