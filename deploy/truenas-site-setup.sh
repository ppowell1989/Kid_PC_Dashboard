#!/usr/bin/env bash
# Puts the GameBoundaries website on the TrueNAS, in its own container next to the hub (it can't see the hub or its data).
#   sudo bash deploy/truenas-site-setup.sh <pool> [port] [--new-password]
# The first run asks for the review password; only its hash is saved. Later runs keep it and just update the pages.
# --new-password asks again and signs everyone out. Remove it all with: docker rm -f gameboundaries-site
{
set -euo pipefail
POOL="${1:?Which pool? For example: NAS}"; shift
PORT=8098; ASK=0
for a in "$@"; do case "$a" in --new-password) ASK=1 ;; *[!0-9]*) echo "Don't know: $a"; exit 1 ;; *) PORT="$a" ;; esac; done
SRC="$(cd "$(dirname "$0")/../site" && pwd)"
DATA="/mnt/$POOL/apps/gameboundaries-site"; ENVF="$DATA/site.env"
[ "$(id -u)" = 0 ] || { echo "Run it with sudo."; exit 1; }
[ -d "/mnt/$POOL" ] || { echo "There is no pool called $POOL."; exit 1; }
if ! docker ps -q -f name='^gameboundaries-site$' | grep -q . && ss -ltnH "sport = :$PORT" | grep -q .; then
  echo "Port $PORT is taken. Run it again with another port after the pool name."; exit 1
fi
mkdir -p "$DATA"; chmod 700 "$DATA"
echo "Building the site..."
docker build -q -t gameboundaries-site "$SRC" >/dev/null
if [ "$ASK" = 1 ] || [ ! -s "$ENVF" ]; then
  # The prompts go to the screen (stderr/tty); the hash is the last line of what it prints.
  hash="$(docker run --rm -i --network none gameboundaries-site python -c '
import sys, server
print(server.hash_password(sys.stdin.readline().rstrip("\n")))' < <(
    while :; do
      read -rsp "Choose a password for people reviewing the site (8 characters or more): " a </dev/tty; echo >/dev/tty
      read -rsp "Same password again: " b </dev/tty; echo >/dev/tty
      if [ "${#a}" -lt 8 ]; then echo "That's shorter than 8." >/dev/tty; elif [ "$a" != "$b" ]; then echo "Those two don't match." >/dev/tty; else break; fi
    done; printf '%s\n' "$a"))"
  (umask 077; echo "SITE_PASSWORD_HASH=$hash" >"$ENVF")
fi
docker rm -f gameboundaries-site >/dev/null 2>&1 || true
docker run -d --name gameboundaries-site --restart unless-stopped --env-file "$ENVF" -p "$PORT:8080" \
  --read-only --cap-drop ALL --security-opt no-new-privileges --memory 256m gameboundaries-site >/dev/null
for _ in $(seq 20); do
  if curl -fs -m 2 "http://127.0.0.1:$PORT/healthz" >/dev/null; then echo "The site is running on port $PORT."; exit 0; fi; sleep 1
done
echo "It didn't start. Its log:"; docker logs --tail 20 gameboundaries-site; exit 1
}
