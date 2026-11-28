#!/bin/sh
set -eu
base=${1:?Supply the staging API base URL}
base=${base%/}
curl --fail --silent --show-error --max-time 30 "$base/health" |
  python3 -c 'import json,sys; assert json.load(sys.stdin)["status"] == "ok"'
for endpoint in profile collections admin/users; do
  code=$(curl --silent --show-error --max-time 30 -o /dev/null -w '%{http_code}' "$base/api/$endpoint")
  [ "$code" = 401 ] || { echo "Expected 401 for $endpoint, got $code" >&2; exit 1; }
done
for domain in phrasex.com www.phrasex.com; do
  curl --fail --silent --show-error --max-time 30 -D - -o /dev/null -X OPTIONS "$base/api/profile" \
    -H "Origin: https://$domain" -H 'Access-Control-Request-Method: PUT' \
    -H 'Access-Control-Request-Headers: authorization,content-type' |
    tr -d '\r' | grep -iFx "access-control-allow-origin: https://$domain" >/dev/null
done
