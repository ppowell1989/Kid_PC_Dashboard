"""Screenshots of the parent dashboard for the website, from a throwaway hub with a made-up family.

    python site/tools/dashboard_shots.py <out-dir> [<folder of <steam appid>.jpg art>]

Starts a hub on a free port with a temporary database, fills it through the same APIs a kid's PC uses, then
photographs each page at phone and laptop size (needs node and playwright). Never touches a real hub.
"""
import json, os, socket, sqlite3, subprocess, sys, tempfile, time
from datetime import datetime, timedelta
from pathlib import Path

import httpx, yaml

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "hub"))
from app.security import hash_password  # noqa: E402

out = Path(sys.argv[1]).resolve(); out.mkdir(parents=True, exist_ok=True)
art = Path(sys.argv[2]).resolve() if len(sys.argv) > 2 else out
tmp = Path(tempfile.mkdtemp())
free = {"weekday": "", "weekend": ""}
cfg = {
    "timezone": "America/New_York",
    "parents": [{"name": n, "password_hash": hash_password("demo")} for n in ("Mom", "Dad")],
    "kids": [{"id": i, "name": n, "device_token": f"tok-{i}", "extension_token": f"ext-{i}", "daily_minutes": m, "bedtime": free}
             for i, n, m in (("theo", "Theo", {"weekday": 90, "weekend": 180}), ("nora", "Nora", {"weekday": 120, "weekend": 180}))],
    "decisions": {"web_mode": "filtered", "game_pass_enabled": True, "friend_verification": "none", "remote_access": "lan_only"},
    "allowed_sites": ["wikipedia.org", "khanacademy.org"], "session_secret": "demo" * 12, "adguard": {"enabled": False},
    "livekit": {"url": "ws://lk", "api_url": "http://127.0.0.1:9", "api_key": "k", "api_secret": "s" * 32, "public_join_base": "https://chat.example.com"},
}
(tmp / "config.yaml").write_text(yaml.safe_dump(cfg))
with socket.socket() as s:
    s.bind(("127.0.0.1", 0)); port = s.getsockname()[1]
hub = subprocess.Popen([sys.executable, "-m", "uvicorn", "app.main:app", "--port", str(port), "--log-level", "warning"], cwd=ROOT / "hub",
                       env=dict(os.environ, HUB_CONFIG=str(tmp / "config.yaml"), HUB_DB=str(tmp / "hub.db")))
url = f"http://127.0.0.1:{port}"
try:
    for _ in range(60):
        try:
            if httpx.get(url + "/healthz").status_code == 200: break
        except httpx.HTTPError: time.sleep(.3)
    P = httpx.Client(base_url=url, timeout=20)
    T, N = (httpx.Client(base_url=url, timeout=20, headers={"Authorization": f"Bearer tok-{k}"}) for k in ("theo", "nora"))

    def ok(r):
        if r.status_code >= 400: print("seed:", r.request.method, r.request.url.path, r.status_code, r.text[:160])
        return r
    ok(P.post("/api/parent/login", json={"name": "Mom", "password": "demo"}))
    GAMES = [(413150, "Stardew Valley", "E10+"), (291550, "Brawlhalla", "E10+"), (620, "Portal 2", "E10+"), (252950, "Rocket League", "E"),
             (1097150, "Fall Guys", "E"), (477160, "Human: Fall Flat", "E10+"), (920210, "LEGO Star Wars: The Skywalker Saga", "E10+"), (105600, "Terraria", "T")]
    db = sqlite3.connect(tmp / "hub.db", timeout=20)
    now = datetime.now().astimezone(__import__("zoneinfo").ZoneInfo("America/New_York")); day = now.date().isoformat()
    iso = lambda **k: (now - timedelta(**k)).isoformat(timespec="seconds")
    for i, (appid, title, rating) in enumerate(GAMES, 1):
        db.execute("INSERT INTO games(id,title,launcher,launch_ref,rating,image_url) VALUES(?,?,'steam',?,?,?)",
                   (i, title, str(appid), rating, f"https://shared.cloudflare.steamstatic.com/store_item_assets/steam/apps/{appid}/header.jpg"))
        for kid in ("theo", "nora"):
            if (kid, i) in (("nora", 8), ("theo", 6)): continue
            db.execute("INSERT INTO approvals(kid_id,game_id) VALUES(?,?)", (kid, i))
            db.execute("INSERT INTO game_play(kid_id,game_id,minutes,last_at) VALUES(?,?,?,?)", (kid, i, 40 * (9 - i) + (15 if kid == "nora" else 0), iso(days=i, hours=i)))
    db.commit()
    apps = {a: {"state": "installed"} for a in ("steam", "chrome", "battlenet", "epic")}
    inst = {str(i): {"state": "installed"} for i in range(1, 9)}
    for C, run, gid, name in ((T, "Stardew Valley", 1, "THEO-PC"), (N, "Rocket League", 4, "NORA-PC")):
        ok(C.post("/api/device/heartbeat", json={"running": run, "active": True, "game_id": gid, "apps": apps, "games": inst, "disk_free_gb": 612, "computer": name}))
    ok(T.post("/api/device/history", json={"visits": [{"url": u, "title": t, "at": iso(minutes=m)} for u, t, m in (
        ("https://www.khanacademy.org/math/cc-fourth-grade-math", "4th grade math | Khan Academy", 75), ("https://stardewvalleywiki.com/Fishing", "Fishing - Stardew Valley Wiki", 58),
        ("https://en.wikipedia.org/wiki/Axolotl", "Axolotl - Wikipedia", 49), ("https://scratch.mit.edu/projects/1", "Maze game on Scratch", 41))],
        "searches": [{"term": t, "at": iso(minutes=m)} for t, m in (("how to catch a legend fish stardew", 59), ("do axolotls sleep", 50), ("scratch maze game", 42))]}))
    ok(P.post("/api/parent/invites", json={"kid_id": "theo", "friend_name": "Max"}))
    ok(P.post("/api/parent/invites", json={"kid_id": "nora", "friend_name": "Priya"}))
    for C, conv, text in ((N, "kids", "are you on yet"), (T, "kids", "after homework. 20 min"), (N, "kids", "ok I'll save you a spot"),
                          (T, "family", "Can we play Rocket League together after dinner?"), (N, "family", "pleeease")):
        ok(C.post("/api/device/chat", json={"text": text, "conv": conv}))
    ok(P.post("/api/parent/chat", json={"text": "OK, until 7. Be nice to each other.", "conv": "family"}))
    ok(T.post("/api/device/requests", json={"kind": "time", "detail": "20", "note": "finishing the harvest festival"}))
    ok(N.post("/api/device/requests", json={"kind": "site", "detail": "scratch.mit.edu", "note": "for my school project"}))
    db.execute("INSERT INTO requests(kid_id,kind,detail,note) VALUES('theo','game','Golf With Your Friends','Max has it and we could all play')")
    sat = now.date() + timedelta(days=(5 - now.weekday()) % 7 or 7)
    for kid in ("theo", "nora"):
        db.execute("DELETE FROM playtimes WHERE kid_id=?", (kid,))
        for wd in range(7):
            end = wd >= 5
            db.execute("INSERT INTO playtimes(kid_id,weekday,daily_minutes,bedtime,windows) VALUES(?,?,?,?,?)", (kid, wd, 180 if end else 90, "21:30" if end or wd == 4 else "20:30", "[]"))
        db.execute("DELETE FROM usage WHERE kid_id=?", (kid,))
        db.execute("INSERT INTO usage(kid_id,day,minutes) VALUES(?,?,?)", (kid, day, 28 if kid == "theo" else 41))
        db.execute("INSERT INTO playtime_dates(kid_id,day,daily_minutes,bedtime,windows,label) VALUES(?,?,240,'21:30','[]','Family game day')", (kid, sat.isoformat()))
        what, mins = ("Stardew Valley", 24) if kid == "theo" else ("Rocket League", 33)
        db.execute("DELETE FROM sessions WHERE kid_id=?", (kid,))
        db.execute("INSERT INTO sessions(kid_id,kind,what,started_at,ended_at) VALUES(?,?,?,?,?)", (kid, "play", what, iso(minutes=mins), iso()))
        db.execute("INSERT INTO sessions(kid_id,kind,what,started_at,ended_at) VALUES(?,?,?,?,?)", (kid, "play", "Portal 2", iso(days=1, minutes=70), iso(days=1, minutes=25)))
    db.commit(); db.close()
    subprocess.run(["node", str(Path(__file__).with_name("dashboard_shots.js")), url, str(out), str(art)], check=True)
finally:
    hub.terminate()
