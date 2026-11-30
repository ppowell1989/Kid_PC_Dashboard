"""Sign-in codes from the kids' account emails: finding the code, reading only the kids' mail, the dashboard API."""
from email.message import EmailMessage

import pytest

from app import mailcodes

# The text of a real Battle.net email (2026-11-27), as Gmail renders its HTML to plain text.
BATTLENET = """ Battle.net Account Verification

| |

| |
| | Hello! If Penguin2016#1892 isn't your account name, don't click anything in this email! |

| |
| [](https://battle.net) |

| |
| Here's your security code: |

*RJ6VBV*

Hello Barrett!

We've received a security request from your Battle.net Account. Please use the code above to verify your access to your account.

*Note: The code will expire in 10 minutes, so please verify soon!*

Enjoy your adventures!
Blizzard Entertainment
| If you have any questions or concerns please visit the Battle.net Support Site[](https://us.battle.net/support/). Blizzard Entertainment, Inc., 1 Blizzard Way, Irvine, CA 92618 |"""

STEAM = """Dear penguin2016,

Here is the Steam Guard code you need to login to account penguin2016:

F7K2Q

This email was generated because of a login attempt from a web or mobile device located at Richmond, Virginia, United States (73.12.4.9).
If you are not attempting to login, please change your Steam password.

Cheers,
The Steam Team"""

EPIC_HTML = """<html><head><style>p{color:red}</style></head><body><table><tr><td><h1>Your one-time security code</h1></td></tr>
<tr><td><p>Hi FlameRaider,</p><p>Here is the code you need to sign in to your Epic Games account:</p></td></tr>
<tr><td><div style="font-size:30px">482913</div></td></tr><tr><td><p>This code expires in 15 minutes. © 2026 Epic Games, Inc.</p></td></tr></table></body></html>"""

MICROSOFT = "Microsoft account\nSecurity code\nPlease use the following security code for the Microsoft account fl***@gmail.com.\nSecurity code: 3718204\nIf you don't recognize the Microsoft account, you can click here to remove your email address from that account."

PASSWORD_CHANGED = """ Battle.net Account - Password Change Notice
This is an automated notification regarding the recent change(s) made to your Battle.net Account: PPOWELL1989+BARRETT@GMAIL.COM.
Your password has recently been modified for your Battle.net Account. If you did not change your password, please ensure your account is secure by visiting the account recovery page here: https://us.battle.net/account/support/account-recovery.html"""

RECEIPT = "Thank you for your order #1517954548 placed on Nov 26 2026. Total: $14.99. Order number 1517954548."


@pytest.mark.parametrize("subject,text,code", [
    ("Battle.net Account Verification", BATTLENET, "RJ6VBV"),
    ("Your Steam account: Access from new web or mobile device", STEAM, "F7K2Q"),
    ("Your Epic Games security code", mailcodes.html_to_text(EPIC_HTML), "482913"),
    ("Microsoft account security code", MICROSOFT, "3718204"),
    ("Battle.net Account - Password Change Notice", PASSWORD_CHANGED, ""),
    ("Your Order From Battle.net - #1517954548 - Placed on Nov 26 2026", RECEIPT, ""),
    ("Welcome to Battle.net, Penguin2016!", "Get games and grow your library on Battle.net. Download the app and sign in.", ""),
])
def test_find_code(subject, text, code):
    assert mailcodes.find_code(subject, text) == code


def test_service_names():
    assert mailcodes.service_for("Battle.net <noreply@battle.net>") == "Battle.net"
    assert mailcodes.service_for("Steam <noreply@steampowered.com>") == "Steam"
    assert mailcodes.service_for("Epic Games <help@acct.epicgames.com>") == "Epic Games"
    assert mailcodes.service_for("Some Shop <hi@shop.example>") == "Some Shop"


def test_suggested_addresses_and_servers():
    assert mailcodes.suggest_addresses("Dad+x@gmail.com", [("adam", "Adam"), ("barrett", "Barrett")]) == {
        "adam": ["dad+adam@gmail.com"], "barrett": ["dad+barrett@gmail.com"]}
    assert mailcodes.server_for("dad@gmail.com") == "imap.gmail.com"
    assert mailcodes.server_for("dad@icloud.com") == "imap.mail.me.com"
    with pytest.raises(mailcodes.MailError):
        mailcodes.server_for("dad@outlook.com")


def raw(to, subject, body, sender="Battle.net <noreply@battle.net>", mid="<1@x>", date="Fri, 27 Nov 2026 14:23:30 +0000"):
    m = EmailMessage()
    m["From"], m["To"], m["Subject"], m["Message-ID"], m["Date"] = sender, to, subject, mid, date
    m.set_content(body)
    return bytes(m)


def _html_only(to, subject, body, sender, mid, date):
    m = EmailMessage()
    m["From"], m["To"], m["Subject"], m["Message-ID"], m["Date"] = sender, to, subject, mid, date
    m.set_content(body, subtype="html")
    return m


class FakeImap:
    """Enough of an IMAP server: a Gmail-style box with X-GM-RAW, holding mail for the kids and the parent."""
    instances = []

    def __init__(self, host, port=993, timeout=None):
        self.host, self.searches, self.selected_readonly = host, [], None
        FakeImap.instances.append(self)

    def login(self, user, pw):
        if pw != "goodpass":
            raise mailcodes.imaplib.IMAP4.error(b"[AUTHENTICATIONFAILED] Invalid credentials (Failure)")
        return "OK", [b"ok"]

    def capability(self):
        return "OK", [b"IMAP4rev1 X-GM-EXT-1 UIDPLUS"]

    def select(self, folder, readonly=False):
        self.selected_readonly = readonly
        return "OK", [str(len(BOX)).encode()]

    def response(self, name):
        return "OK", [b"777"]

    def uid(self, cmd, *args):
        if cmd == "SEARCH":
            self.searches.append(args)
            q = args[-1]
            lo = int(args[1].split(":")[0])
            hits = [u for u, (to, *_r) in BOX.items() if any(a in q for a in [to.lower()])]
            hits = [u for u in hits if u >= lo] or [max(BOX)]      # IMAP's n:* quirk: always the newest one
            return "OK", [" ".join(str(u) for u in hits).encode()]
        if cmd == "FETCH":
            to, subject, body, sender = BOX[int(args[0])]
            return "OK", [(b"1 (UID 1 BODY[] {1}", raw(to, subject, body, sender, mid=f"<{int(args[0])}@x>")), b")"]
        raise AssertionError(cmd)

    def logout(self):
        return "BYE", []


BOX = {}


@pytest.fixture
def imap(monkeypatch):
    BOX.clear()
    BOX.update({
        1: ("dad+barrett@gmail.com", "Battle.net Account Verification", BATTLENET, "Battle.net <noreply@battle.net>"),
        2: ("dad@gmail.com", "Your bank statement", "Private: your statement code is 99887766", "Bank <hi@bank.example>"),
        3: ("dad+adam@gmail.com", "Your Steam account: Access from new web or mobile device", STEAM, "Steam <noreply@steampowered.com>"),
    })
    FakeImap.instances.clear()
    monkeypatch.setattr(mailcodes.imaplib, "IMAP4_SSL", FakeImap)
    monkeypatch.setattr(mailcodes, "FRESH_SECONDS", 0)
    return FakeImap


def link(parent, password="goodpass"):
    return parent.post("/api/parent/mail/link", json={"user": "dad@gmail.com", "password": password})


def test_link_reads_only_kids_mail(parent, imap):
    assert link(parent, "nope").status_code == 400
    r = link(parent)
    assert r.status_code == 200, r.text
    d = r.json()
    assert d["linked"] and d["host"] == "imap.gmail.com"
    assert {k["id"]: k["addresses"] for k in d["kids"]} == {"adam": ["dad+adam@gmail.com"], "barrett": ["dad+barrett@gmail.com"]}
    m = parent.get("/api/parent/mail").json()
    got = {(x["kid_id"], x["service"], x["code"]) for x in m["messages"]}
    assert got == {("barrett", "Battle.net", "RJ6VBV"), ("adam", "Steam", "F7K2Q")}
    assert "password" not in m and "goodpass" not in str(m)
    # the bank email to the parent's own address was never fetched, and the box was opened read-only
    assert all(not any("dad@gmail.com " in str(a) for a in s) for i in imap.instances for s in i.searches)
    assert all(i.selected_readonly in (None, True) for i in imap.instances)
    assert not any("bank" in str(x).lower() for x in m["messages"])


def test_new_mail_and_no_repeats(parent, imap):
    link(parent)
    BOX[4] = ("dad+adam@gmail.com", "Your Epic Games security code", "Here is your security code:\n\n482913\n", "Epic Games <help@acct.epicgames.com>")
    parent.get("/api/parent/mail")
    parent.get("/api/parent/mail")
    msgs = parent.get("/api/parent/mail?kid_id=adam").json()["messages"]
    assert [x["code"] for x in msgs].count("482913") == 1
    assert {x["kid_id"] for x in msgs} == {"adam"}


def test_codes_show_on_home_until_done(parent, imap, monkeypatch):
    from datetime import datetime, timezone
    link(parent)
    # the fixture's mail is from Nov 27; pretend it's a few minutes later
    real = mailcodes.fresh_codes
    monkeypatch.setattr(mailcodes, "fresh_codes", lambda db, now=None: real(db, datetime(2026, 11, 27, 14, 30, tzinfo=timezone.utc)))
    codes = parent.get("/api/parent/mail/codes").json()["codes"]
    assert {(c["kid_id"], c["code"]) for c in codes} == {("barrett", "RJ6VBV"), ("adam", "F7K2Q")}
    assert parent.post(f"/api/parent/mail/{codes[0]['id']}/seen").status_code == 200
    assert [c["id"] for c in parent.get("/api/parent/mail/codes").json()["codes"]] == [codes[1]["id"]]
    # half an hour later it's old news
    monkeypatch.setattr(mailcodes, "fresh_codes", lambda db, now=None: real(db, datetime(2026, 11, 27, 15, 0, tzinfo=timezone.utc)))
    assert parent.get("/api/parent/mail/codes").json()["codes"] == []


def test_show_on_pc_sends_a_parent_message(parent, imap):
    from tests.conftest import ADAM
    link(parent)
    steam = next(x for x in parent.get("/api/parent/mail").json()["messages"] if x["kid_id"] == "adam")
    r = parent.post(f"/api/parent/mail/{steam['id']}/show")
    assert r.status_code == 201 and r.json()["text"] == "Your Steam code: F7K2Q"
    cmds = parent.get("/api/device/rules", headers=ADAM).json().get("commands", [])
    assert any(c["kind"] == "message" and "F7K2Q" in c["arg"] for c in cmds)


def test_open_email_and_kid_addresses(parent, imap):
    link(parent)
    one = parent.get("/api/parent/mail").json()["messages"][0]
    full = parent.get(f"/api/parent/mail/{one['id']}").json()
    assert full["body"] and full["subject"]
    assert parent.put("/api/parent/mail", json={"kids": {"adam": ["not-an-address"]}}).status_code == 422
    d = parent.put("/api/parent/mail", json={"kids": {"adam": ["Adam.Games@Gmail.com"], "barrett": []}}).json()
    assert {k["id"]: k["addresses"] for k in d["kids"]} == {"adam": ["adam.games@gmail.com"], "barrett": []}


def test_unlink_forgets_password_and_mail_is_pruned(parent, imap):
    from datetime import datetime, timezone

    from app import retention
    from app.main import app
    link(parent)
    assert parent.delete("/api/parent/mail").status_code == 200
    assert parent.get("/api/parent/mail").json()["linked"] is False
    assert parent.get("/api/parent/mail").json()["messages"]           # kept until the retention window
    retention.prune(app.state.db, datetime(2026, 12, 30, tzinfo=timezone.utc))
    assert parent.get("/api/parent/mail").json()["messages"] == []


def test_mail_server_down_shows_error(parent, imap, monkeypatch):
    link(parent)

    def down(*a, **k):
        raise OSError("Network is unreachable")
    monkeypatch.setattr(mailcodes.imaplib, "IMAP4_SSL", down)
    d = parent.get("/api/parent/mail").json()
    assert "Can't reach imap.gmail.com" in d["error"]
    assert d["messages"]


def test_parse_html_only_message():
    m = mailcodes.parse(bytes(_html_only("dad+adam@gmail.com", "Your Epic Games security code", EPIC_HTML,
                                         "Epic Games <help@acct.epicgames.com>", "<e@x>", "Fri, 27 Nov 2026 14:23:30 +0000")))
    assert m["code"] == "482913" and m["service"] == "Epic Games" and "dad+adam@gmail.com" in m["to"]
    assert "color:red" not in m["body"]
