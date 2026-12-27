"""Makes the Steam files the helper reads accepted gifts from (SteamLicences.cs), for a made-up account.

Usage: steam_gift_files.py <Steam folder> <hub.db>. Written apart from the helper's own code, so the two check each other.
Also puts both games' store pages in the hub's cache, so the test doesn't depend on Steam's website."""
import json
import sqlite3
import struct
import sys
import time
from pathlib import Path

ACCOUNT = 123456789
GIFT, SHARED = (84683, 418530, "Spelunky 2"), (555, 777, "Shared Game")


def valve_random(seed: int):
    """Source engine CUniformRandomStream, RandomInt(32, 126)."""
    def step(n: int) -> int:
        n = 16807 * (n % 127773) - 2836 * (n // 127773)
        return n + 0x7fffffff if n < 0 else n
    n, table = seed, [0] * 32
    for j in range(39, -1, -1):
        n = step(n)
        if j < 32:
            table[j] = n
    last = table[0]
    while True:
        n = step(n)
        i = last // 0x4000000
        last, table[i] = table[i], n
        if last <= 0x7fffffff - 0x80000000 % 95:
            yield 32 + last % 95


def varint(n: int) -> bytes:
    out = b""
    while n > 127:
        out, n = out + bytes([n & 127 | 128]), n >> 7
    return out + bytes([n])


def field(number: int, value) -> bytes:
    if isinstance(value, bytes):
        return varint(number << 3 | 2) + varint(len(value)) + value
    return varint(number << 3) + varint(value)


def licence(package: int, paid: int) -> bytes:
    return field(1, package) + field(2, int(time.time())) + varint(3 << 3 | 5) + bytes(4) + field(6, paid) + field(8, b"US")


def package(pid: int, app: int) -> bytes:
    number = lambda key, v: b"\x02" + key + b"\0" + struct.pack("<i", v)
    details = b"\0" + str(pid).encode() + b"\0" + number(b"packageid", pid) + number(b"billingtype", 1) + \
        b"\0appids\0" + number(b"0", app) + b"\x08" + b"\0depotids\0" + number(b"0", app + 1) + b"\x08" + b"\x08\x08"
    return struct.pack("<I", pid) + bytes(20) + struct.pack("<I", 42) + bytes(8) + details


def put(path: Path, data: bytes) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)


steam = Path(sys.argv[1])
db = sqlite3.connect(sys.argv[2], timeout=30)
for _, app, name in (GIFT, SHARED):
    page = {"appid": str(app), "name": name, "type": "game", "image_url": "", "adult": False, "free": False, "together": ""}
    db.execute("INSERT OR REPLACE INTO kv(key,value) VALUES(?,?)", (f"steam:{app}", json.dumps({"_at": time.time(), "app": page})))
db.commit()
db.close()

licences = field(1, 1) + field(2, licence(SHARED[0], 1025)) + field(2, licence(GIFT[0], 8))
put(steam / f"userdata/{ACCOUNT}/config/licensecache", bytes(a ^ b for a, b in zip(licences + bytes(4), valve_random(ACCOUNT))))
put(steam / "appcache/packageinfo.vdf", struct.pack("<II", 0x06565528, 1) + package(*SHARED[:2]) + package(*GIFT[:2]) + b"\xff" * 4)
stamp = time.strftime("[%Y-%m-%d %H:%M:%S] ")
put(steam / "logs/parental_log.txt", "".join(stamp + line + "\r\n" for line in (
    "Settings dump:", f"\tAccount ID: {ACCOUNT}", "\tEnabled: true", "\tBase list: 1 (Block all games)", "\tCustom list:",
    f"\t\t{SHARED[1]} (allowed)", "\tEnabled features (101e):", "\t\tStore")).encode())
put(steam / "config/loginusers.vdf", (f'"users"\n{{\n\t"{76561197960265728 + ACCOUNT}"\n\t{{\n\t\t"AccountName"\t\t"kid"\n'
                                      '\t\t"PersonaName"\t\t"Kid"\n\t\t"MostRecent"\t\t"1"\n\t}\n}\n').encode())
