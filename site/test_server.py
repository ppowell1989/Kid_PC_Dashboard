"""The review site gives nothing away without the password."""
import http.client, sys, threading
from http.server import ThreadingHTTPServer
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).parent))
import server


@pytest.fixture
def get():
    class H(server.Handler):
        gate, pages = server.Gate(server.hash_password("review-test")), server.build()
        signin = (server.HERE / "signin.html").read_text("utf-8")
        def log_message(self, *a): pass
    s = ThreadingHTTPServer(("127.0.0.1", 0), H); threading.Thread(target=s.serve_forever, daemon=True).start()

    def call(path, password=None, cookie=""):
        c = http.client.HTTPConnection("127.0.0.1", s.server_port, timeout=5)
        c.request("POST" if password else "GET", path, f"password={password}" if password else None, {"Cookie": cookie} if cookie else {})
        r = c.getresponse(); return r.status, r.read(), r.headers
    yield call
    s.shutdown()


def test_locked_without_the_password(get):
    for p in ["/", "/features", "/assets/site.css", "/assets/shots/home.webp", "/server.py"]:
        status, body, _ = get(p)
        assert status == 401 and b"private review" in body and b"Asking is built in" not in body
    assert get("/", cookie="gb_review=9999999999.abc")[0] == 401


def test_password_opens_every_page_and_picture(get):
    status, _, h = get("/about", password="review-test")
    assert (status, h["Location"]) == (303, "/about")
    cookie = h["Set-Cookie"].split(";")[0]
    for p, _ in server.NAV:
        status, body, _ = get(p, cookie=cookie)
        assert status == 200 and b"{{" not in body
    assert get("/assets/shots/home.webp", cookie=cookie)[0] == 200
    assert get("/assets/../server.py", cookie=cookie)[0] == 404


def test_guessing_is_stopped(get):
    codes = [get("/", password="wrong-one")[0] for _ in range(server.PER_IP + 1)]
    assert codes == [401] * server.PER_IP + [429]
    assert get("/", password="review-test")[0] == 429
