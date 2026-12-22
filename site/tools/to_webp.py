"""Makes web-sized pictures: python to_webp.py <kid screen dir> <dashboard dir>  (writes ../assets/shots)"""
import sys
from pathlib import Path
from PIL import Image

out = Path(__file__).resolve().parents[1] / "assets/shots"; out.mkdir(exist_ok=True)
KID = "home catalogue lock warning chat-friend family themes blocks-home royale-home speedway-home retro-home clean-home".split()
DASH = "phone-home phone-requests phone-activity phone-screentime phone-messages laptop-games laptop-screentime laptop-web laptop-family".split()
for folder, names, width in ((sys.argv[1], KID, 1500), (sys.argv[2], DASH, 1500)):
    for n in names:
        im = Image.open(Path(folder) / f"{n}.png").convert("RGB")
        w = 640 if n.startswith("phone") else width
        im.resize((w, round(im.height * w / im.width)), Image.LANCZOS).save(out / f"{n}.webp", quality=84, method=6)
