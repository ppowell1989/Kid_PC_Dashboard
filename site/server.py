"""The GameBoundaries website, behind one shared password for internal review.

Python standard library only. Nothing is served without the password, pictures included.

    python server.py hash                 asks for a password and prints its hash
    SITE_PASSWORD_HASH=... python server.py     serves on :8080

Pages are HTML fragments in pages/ ("title | description" on the first line), put into layout.html at start.
{{pc name | alt text}}, {{laptop ...}} and {{phone ...}} place a screenshot from assets/shots in a device frame.
"""
import base64, getpass, hashlib, hmac, html, os, re, secrets, struct, sys, threading, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

HERE = Path(__file__).resolve().parent
NAV = [("/", "Home"), ("/features", "Features"), ("/how-it-works", "How it works"), ("/safety", "Safety and privacy"), ("/about", "About us"), ("/questions", "Questions")]
TYPES = {".css": "text/css; charset=utf-8", ".js": "text/javascript; charset=utf-8", ".svg": "image/svg+xml", ".webp": "image/webp", ".woff2": "font/woff2", ".txt": "text/plain; charset=utf-8"}
COOKIE, DAYS = "gb_review", 30
WINDOW, PER_IP, PER_ALL = 600, 8, 60      # wrong passwords allowed in 10 minutes: from one address, and in total


# ---------------------------------------------------------------- password and cookie

def hash_password(pw: str) -> str:
    salt = secrets.token_bytes(16)
    dk = hashlib.scrypt(pw.encode(), salt=salt, n=2**14, r=8, p=1)
    return "scrypt:" + base64.urlsafe_b64encode(salt + dk).decode()


def check_password(pw: str, stored: str) -> bool:
    raw = base64.urlsafe_b64decode(stored.removeprefix("scrypt:"))
    return hmac.compare_digest(hashlib.scrypt(pw.encode(), salt=raw[:16], n=2**14, r=8, p=1), raw[16:])


class Gate:
    def __init__(self, stored: str):
        self.stored = stored
        self.key = hashlib.sha256(b"cookie:" + stored.encode()).digest()   # a new password signs everyone out
        self.wrong: list[tuple[float, str]] = []
        self.lock = threading.Lock()

    def token(self) -> str:
        until = str(int(time.time()) + DAYS * 86400)
        return until + "." + hmac.new(self.key, until.encode(), "sha256").hexdigest()

    def valid(self, token: str) -> bool:
        until, _, sig = token.partition(".")
        good = hmac.new(self.key, until.encode(), "sha256").hexdigest()
        return until.isdigit() and hmac.compare_digest(sig.encode(), good.encode()) and int(until) > time.time()

    def try_password(self, pw: str, ip: str) -> str:
        """"" when right, else what to tell the visitor."""
        with self.lock:      # one at a time, which also keeps guessing slow
            now = time.time()
            self.wrong = [w for w in self.wrong if now - w[0] < WINDOW]
            if len(self.wrong) >= PER_ALL or sum(w[1] == ip for w in self.wrong) >= PER_IP:
                return "Too many wrong passwords. Try again in 10 minutes."
            if check_password(pw, self.stored): return ""
            self.wrong.append((now, ip))
            return "That password isn't right."


# ---------------------------------------------------------------- pages

def webp_size(path: Path) -> tuple[int, int]:
    b = path.read_bytes()[:30]
    if b[12:16] == b"VP8 ": w, h = struct.unpack("<HH", b[26:30]); return w & 0x3FFF, h & 0x3FFF
    if b[12:16] == b"VP8L": v = struct.unpack("<I", b[21:25])[0]; return (v & 0x3FFF) + 1, (v >> 14 & 0x3FFF) + 1
    return int.from_bytes(b[24:27], "little") + 1, int.from_bytes(b[27:30], "little") + 1


def shot(m: re.Match) -> str:
    kind, name, alt = m[1], m[2], html.escape(m[3].strip())
    w, h = webp_size(HERE / "assets/shots" / f"{name}.webp")
    return f'<div class="dev {kind}"><img src="/assets/shots/{name}.webp" width="{w}" height="{h}" alt="{alt}"{"" if m[4] else " loading=lazy"}></div>'


def build() -> dict[str, bytes]:
    layout = (HERE / "layout.html").read_text("utf-8")
    out = {}
    for path, name in NAV:
        head, _, body = (HERE / "pages" / f"{path.strip('/') or 'home'}.html").read_text("utf-8").partition("\n")
        title, desc = (html.escape(x.strip()) for x in head.split("|"))
        nav = "".join(f'<a href="{p}"{" aria-current=page" if p == path else ""}>{n}</a>' for p, n in NAV)
        body = re.sub(r"\{\{(pc|laptop|phone) ([\w-]+) \|([^}!]+)(!?)\}\}", shot, body)
        out[path] = layout.replace("{title}", title).replace("{desc}", desc).replace("{nav}", nav).replace("{body}", body).encode()
    return out


# ---------------------------------------------------------------- server

class Handler(BaseHTTPRequestHandler):
    gate: Gate
    pages: dict[str, bytes]
    signin: str
    server_version, sys_version, protocol_version = "GameBoundaries", "", "HTTP/1.1"
    timeout = 30

    def reply(self, code: int, body: bytes = b"", ctype: str = "text/html; charset=utf-8", cache: str = "no-store", **headers):
        self.send_response(code)
        for k, v in {"Content-Type": ctype, "Content-Length": str(len(body)), "Cache-Control": cache, "X-Robots-Tag": "noindex, nofollow",
                     "X-Content-Type-Options": "nosniff", "X-Frame-Options": "DENY", "Referrer-Policy": "same-origin",
                     "Content-Security-Policy": "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'; form-action 'self'; base-uri 'none'",
                     **{k.replace("_", "-"): v for k, v in headers.items()}}.items():
            self.send_header(k, v)
        self.end_headers()
        if self.command != "HEAD": self.wfile.write(body)

    def path_only(self) -> str:
        p = urlsplit(self.path).path
        return p.rstrip("/") or "/"

    def signed_in(self) -> bool:
        return any(self.gate.valid(c.strip()[len(COOKIE) + 1:]) for c in self.headers.get("Cookie", "").split(";") if c.strip().startswith(COOKIE + "="))

    def ask(self, error: str = "", code: int = 401):
        self.reply(code, self.signin.replace("{error}", html.escape(error)).encode())

    def do_GET(self):
        p = self.path_only()
        if p == "/healthz": return self.reply(200, b"ok", "text/plain")
        if p == "/robots.txt": return self.reply(200, b"User-agent: *\nDisallow: /\n", "text/plain")
        if not self.signed_in(): return self.ask()
        if p in self.pages: return self.reply(200, self.pages[p], cache="private, no-cache")
        if p.startswith("/assets/"):
            f = (HERE / p.lstrip("/")).resolve()
            if f.is_relative_to(HERE / "assets") and f.suffix in TYPES and f.is_file():
                return self.reply(200, f.read_bytes(), TYPES[f.suffix], "private, max-age=600")
        self.reply(404, self.pages["/"].replace(b"<main>", b'<main><p class="lost">That page doesn\'t exist, so here is the home page.</p>'))

    do_HEAD = do_GET

    def do_POST(self):
        size = int(self.headers.get("Content-Length") or 0) if (self.headers.get("Content-Length") or "0").isdigit() else 9999
        if size > 2000:
            self.close_connection = True
            return self.reply(413)
        form = parse_qs(self.rfile.read(size).decode("utf-8", "replace"))
        # Only the Cloudflare tunnel reaches this server from outside, and it sets CF-Connecting-IP itself.
        ip = self.headers.get("CF-Connecting-IP") or self.client_address[0]
        error = self.gate.try_password(form.get("password", [""])[0], ip)
        if error: return self.ask(error, 429 if error.startswith("Too") else 401)
        p = self.path_only()
        https = "https" in (self.headers.get("X-Forwarded-Proto", ""), ) or '"https"' in self.headers.get("CF-Visitor", "")
        self.reply(303, Location=p if p in self.pages else "/",
                   Set_Cookie=f"{COOKIE}={self.gate.token()}; Path=/; Max-Age={DAYS * 86400}; HttpOnly; SameSite=Lax{'; Secure' if https else ''}")

    def log_message(self, fmt, *args):
        print(f"{self.log_date_time_string()} {fmt % args}", flush=True)


def main():
    if sys.argv[1:] == ["hash"]:
        pw = getpass.getpass("Password for the review site: ")
        if len(pw) < 8: raise SystemExit("Use at least 8 characters.")
        if pw != getpass.getpass("Same password again: "): raise SystemExit("Those two don't match.")
        return print(hash_password(pw))
    stored = os.environ.get("SITE_PASSWORD_HASH", "")
    if not stored.startswith("scrypt:"): raise SystemExit("SITE_PASSWORD_HASH is not set. Make one with: python server.py hash")
    Handler.gate, Handler.pages = Gate(stored), build()
    Handler.signin = (HERE / "signin.html").read_text("utf-8")
    ThreadingHTTPServer(("", int(os.environ.get("PORT", "8080"))), Handler).serve_forever()


if __name__ == "__main__":
    main()
