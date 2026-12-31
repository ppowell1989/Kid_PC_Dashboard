#!/usr/bin/env bash
# The boys' own modded Minecraft Java server ("Ships and Ores") on the TrueNAS, for the home network only.
#   sudo bash deploy/truenas-minecraft-setup.sh <pool> [port]
# Run it again to update or repair it: the world, settings and players stay. The mods must be the same files as in
# .minecraft-ships\mods on both kid PCs, so change them in both places together.
# Only the players in whitelist.json can join, with their real Minecraft accounts. Don't forward the port on the router.
# World: /mnt/<pool>/apps/minecraft-ships/data   Nightly copies, kept a week: .../backups
# Remove it with: docker rm -f minecraft-ships minecraft-ships-backup   (the folder above stays until you delete it)
{
set -euo pipefail
POOL="${1:?Which pool? For example: NAS}"; PORT="${2:-25566}"
FORGE=47.4.32
SERVER_IMAGE="itzg/minecraft-server:java17"; BACKUP_IMAGE="itzg/mc-backup:latest"
ROOT="/mnt/$POOL/apps/minecraft-ships"; DATA="$ROOT/data"; ENVF="$ROOT/rcon.env"
RUN_AS=568                                   # TrueNAS's own "apps" user, so the server never runs as root
[ "$(id -u)" = 0 ] || { echo "Run it with sudo."; exit 1; }
[ -d "/mnt/$POOL" ] || { echo "There is no pool called $POOL."; exit 1; }
case "$PORT" in ''|*[!0-9]*) echo "The port must be a number."; exit 1 ;; esac
if ! docker ps -q -f name='^minecraft-ships$' | grep -q . && ss -ltnH "sport = :$PORT" | grep -q .; then
  echo "Port $PORT is taken. Run it again with another port after the pool name."; exit 1
fi
free_gb="$(awk '/^MemAvailable/{print int($2/1048576)}' /proc/meminfo)"
[ "$free_gb" -ge 8 ] || docker ps -q -f name='^minecraft-ships$' | grep -q . \
  || { echo "Only $free_gb GB of memory is free and the server needs 8. Nothing was changed."; exit 1; }

mkdir -p "$DATA/mods" "$ROOT/backups"; chmod 750 "$ROOT"
NEW="$(mktemp -d "$ROOT/mods.XXXXXX")"; trap 'rm -rf "$NEW"' EXIT
echo "Getting the mods..."
while read -r sha path; do
  f="$NEW/${path##*/}"
  if [ -f "$DATA/mods/${path##*/}" ]; then cp "$DATA/mods/${path##*/}" "$f"; fi
  echo "$sha  $f" | sha1sum -c --status 2>/dev/null || curl -fsSL --retry 3 -o "$f" "https://cdn.modrinth.com/data/$path"
  echo "$sha  $f" | sha1sum -c --status || { echo "${path##*/} is not the file the kid PCs have. Nothing was changed."; exit 1; }
done <<'MODS'
b13d912b9247a38d66d11598c121442585a1c1e9 LNytGWDc/versions/8amzvn9x/create-1.20.1-6.0.8.jar
6e3b935c1ecfcf485787749b30eb797f2fd8d083 EO8aSHxh/versions/7wGdKm4q/eureka-1201-1.7.0.jar
f751c96d858698ddf944cdf45badd0065ddf7e8d ordsPcFz/versions/mgARHmaN/kotlinforforge-4.13.0-all.jar
8a3f948f8c505ee92dae915ec0a1593594eb2667 Cg6Uc79H/versions/SOJzuYxC/Mantle-1.20.1-1.11.104.jar
94d07ec0ff45c49f5908beff7acb9fbec43fdde5 rxIIYO6c/versions/kJ9LD194/TConstruct-1.20.1-3.11.2.166.jar
bd3478fcd43d4168950dfa7e77188d7bb12fd43e V5ujR2yw/versions/pOkdwuUh/valkyrienskies-120-2.4.11.jar
MODS

# Who can join, and who may use game commands (level 2: creative mode, give, teleport; not stop or ban).
# Written once, so later changes made with /whitelist stay.
if [ ! -s "$DATA/whitelist.json" ]; then cat >"$DATA/whitelist.json" <<'JSON'
[
  {"uuid": "0d6b545c-0e13-4f51-a553-a28086fbfa7b", "name": "flamebloodeater"},
  {"uuid": "09c9923d-af2e-4c48-990d-4895532919ac", "name": "Lundge"}
]
JSON
fi
if [ ! -s "$DATA/ops.json" ]; then cat >"$DATA/ops.json" <<'JSON'
[
  {"uuid": "0d6b545c-0e13-4f51-a553-a28086fbfa7b", "name": "flamebloodeater", "level": 2, "bypassesPlayerLimit": false},
  {"uuid": "09c9923d-af2e-4c48-990d-4895532919ac", "name": "Lundge", "level": 2, "bypassesPlayerLimit": false}
]
JSON
fi
[ -s "$ENVF" ] || (umask 077; echo "RCON_PASSWORD=$(head -c 24 /dev/urandom | base64 | tr -dc A-Za-z0-9)" >"$ENVF")

echo "Getting the server program..."
docker pull -q "$SERVER_IMAGE" >/dev/null; docker pull -q "$BACKUP_IMAGE" >/dev/null
docker rm -f minecraft-ships-backup >/dev/null 2>&1 || true
docker stop -t 90 minecraft-ships >/dev/null 2>&1 || true      # lets it save the world first
docker rm minecraft-ships >/dev/null 2>&1 || true
rm -rf "$DATA/mods"; mv "$NEW" "$DATA/mods"; chmod 755 "$DATA/mods"
chown -R "$RUN_AS:$RUN_AS" "$DATA" "$ROOT/backups"

# Flying is allowed because the server otherwise kicks anyone standing on a moving ship.
# The boys keep their things when they die (set at every start).
docker run -d --name minecraft-ships --restart unless-stopped --stop-timeout 90 --memory 8g \
  --security-opt no-new-privileges --env-file "$ENVF" -v "$DATA:/data" -p "$PORT:25565" \
  -e EULA=TRUE -e UID="$RUN_AS" -e GID="$RUN_AS" -e TYPE=FORGE -e VERSION=1.20.1 -e FORGE_VERSION="$FORGE" \
  -e INIT_MEMORY=2G -e MAX_MEMORY=6G -e TZ=America/New_York \
  -e ONLINE_MODE=TRUE -e ENABLE_WHITELIST=TRUE -e ENFORCE_WHITELIST=TRUE -e OP_PERMISSION_LEVEL=2 \
  -e ALLOW_FLIGHT=TRUE -e SPAWN_PROTECTION=0 -e MODE=survival -e DIFFICULTY=normal -e MAX_PLAYERS=8 \
  -e RCON_CMDS_STARTUP="gamerule keepInventory true" -e MOTD="Ships and Ores" "$SERVER_IMAGE" >/dev/null

echo "Starting. The first time takes a few minutes, while it makes the world."
for i in $(seq 120); do
  state="$(docker inspect -f '{{.State.Health.Status}} {{.RestartCount}}' minecraft-ships)"
  case "$state" in
    "healthy "*)
      docker run -d --name minecraft-ships-backup --restart unless-stopped --user "$RUN_AS:$RUN_AS" \
        --network container:minecraft-ships --env-file "$ENVF" --security-opt no-new-privileges --cap-drop ALL \
        -v "$DATA:/data:ro" -v "$ROOT/backups:/backups" -e TZ=America/New_York \
        -e BACKUP_INTERVAL=24h -e INITIAL_DELAY=10m -e PRUNE_BACKUPS_DAYS=7 -e PAUSE_IF_NO_PLAYERS=true "$BACKUP_IMAGE" >/dev/null
      echo "The Minecraft server is running on port $PORT."; exit 0 ;;
    *" "[3-9]*) break ;;
  esac
  sleep 5
done
echo "It didn't start. Its log:"; docker logs --tail 40 minecraft-ships 2>&1 | grep -v -i password; exit 1
}
