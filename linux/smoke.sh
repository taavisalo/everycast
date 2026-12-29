#!/bin/sh
# Run only on an isolated Linux test runner with Docker.
set -eu
cd "$(dirname "$0")/.."
tmp=$(mktemp -d)
container="everycast-test-$$"
cleanup() {
  docker rm -f "$container" >/dev/null 2>&1 || true
  rm -rf "$tmp"
}
trap cleanup EXIT
unzip -q dist/Everycast-12.4.zip -d "$tmp"
export JELLYFIN_URL=http://127.0.0.1:8096
docker run -d --name "$container" --network host \
  -v "$tmp/Jellyfin.Plugin.Everycast.dll:/config/plugins/Everycast_0.1.0.0/Jellyfin.Plugin.Everycast.dll:ro" \
  jellyfin/jellyfin:12.4
for attempt in $(seq 1 90); do
  if curl -fsS --max-time 3 "$JELLYFIN_URL/web/index.html" -o "$tmp/index" 2>/dev/null &&
    grep -q '/everycast/web.js' "$tmp/index"; then
    curl -fsS "$JELLYFIN_URL/everycast/web.js" -o "$tmp/web.js"
    cmp "$tmp/web.js" src/web.js
    code=$(curl -sS -o "$tmp/reply" -w '%{http_code}' -H "Origin: $JELLYFIN_URL" -d '{}' "$JELLYFIN_URL/everycast/api")
    test "$code" = 401
    grep -q 'Sign in to Jellyfin' "$tmp/reply"
    exit 0
  fi
  sleep 2
done
docker logs --tail 100 "$container"
exit 1
