"""Where the tab bar really is on the iPhone's screen, on a long page and on a short one. Temporary CI probe.
Serves a page with the dashboard's own app.css to the app in the simulator; the page asks for a screenshot of each state."""
import http.server, io, re, subprocess, sys, threading, time
from pathlib import Path
from PIL import Image

css, label, done = Path(sys.argv[1]).read_text(), sys.argv[2], threading.Event()
PAGE = """<!doctype html><meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
<style>%s nav{background:#f0f!important;backdrop-filter:none!important}</style>
<body><div class="sky"></div><main id="app"><h2 class="title">Probe</h2><div id="fill"></div></main>
<nav><button class="on">A</button><button>B</button></nav>
<script>
const wait = (ms) => new Promise((r) => setTimeout(r, ms));
(async () => {
  for (const [n, h] of [["long", 1800], ["short", 200], ["long2", 1800], ["short2", 200]]) {
    document.getElementById("fill").style.height = h + "px"; scrollTo(0, 0); await wait(1500);
    const r = document.querySelector("nav").getBoundingClientRect(), p = getComputedStyle(document.querySelector("nav")).paddingBottom;
    await fetch(`/shot?n=${n}&navtop=${r.top}&navbottom=${r.bottom}&pad=${p}&inner=${innerHeight}&doc=${document.documentElement.scrollHeight}`);
  }
  await fetch("/done");
})();
</script>""" % css


class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass

    def do_GET(self):
        if self.path.startswith("/shot"):
            f = f"/tmp/{label}-{re.search('n=(\\w+)', self.path)[1]}.png"
            subprocess.run(["xcrun", "simctl", "io", "booted", "screenshot", f], capture_output=True)
            im = Image.open(f).convert("RGB"); x = 6
            rows = [y for y in range(im.height) if (lambda p: p[0] > 200 and p[1] < 80 and p[2] > 200)(im.getpixel((x, y)))]
            print(f"PROBE {label} {self.path[6:]} screen={im.height} bar={rows[0] if rows else None}..{rows[-1] if rows else None}", flush=True)
        body = PAGE.encode() if self.path == "/" else b"ok"
        self.send_response(200); self.send_header("content-type", "text/html; charset=utf-8"); self.end_headers(); self.wfile.write(body)
        if self.path == "/done": done.set()


srv = http.server.ThreadingHTTPServer(("127.0.0.1", 8099), H)
threading.Thread(target=srv.serve_forever, daemon=True).start()
subprocess.run(["xcrun", "simctl", "terminate", "booted", "gg.havitz.kidspc.parent"], capture_output=True)
subprocess.run(["xcrun", "simctl", "launch", "booted", "gg.havitz.kidspc.parent", "-home", "http://127.0.0.1:8099"], check=True)
print("PROBE", label, "finished" if done.wait(150) else "TIMED OUT", flush=True)
