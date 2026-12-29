#!/usr/bin/env bash
set -euo pipefail

image="${1:?usage: dispatcher_image_smoke.sh <local-dispatcher-image>}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
fixture="$root/src/Coverage.Dispatcher/fixtures/cobertura.xml"
tmp_dir="$(mktemp -d)"
container_id=""

cleanup() {
  local status=$?
  if [[ -n "$container_id" ]]; then
    if (( status != 0 )); then
      docker logs --tail 80 "$container_id" >&2 || true
    fi
    docker rm -f "$container_id" >/dev/null || status=1
  fi
  rm -rf -- "$tmp_dir"
  exit "$status"
}
trap cleanup EXIT

# Keep the bind mount writable and removable by the runner's user.
mkdir "$tmp_dir/data"
container_id=$(docker run -d --pull=never --user "$(id -u):$(id -g)" \
  -p 127.0.0.1::8080 -v "$tmp_dir/data:/var/lib/coverage-dispatcher" "$image")
base_url="http://$(docker port "$container_id" 8080/tcp)"
curl -fsS --retry 15 --retry-delay 1 --retry-all-errors --max-time 5 \
  "$base_url/health" -o /dev/null
curl -fsS --max-time 30 "$base_url/api/coverage/ingest" \
  -F "file=@$fixture;type=application/xml" -F serviceUk=coverage-sample -F env=smoke \
  -o "$tmp_dir/ingest.json"

run_id=$(python3 - "$tmp_dir/ingest.json" <<'PY'
import json, re, sys
with open(sys.argv[1], encoding="utf-8") as stream:
    receipt = json.load(stream)
if receipt.get("status") != "received" or not re.fullmatch("[0-9a-f]{32}", receipt.get("runId", "")):
    raise SystemExit(f"Unexpected ingest response: {receipt!r}")
print(receipt["runId"])
PY
)
cmp "$fixture" "$tmp_dir/data/runs/$run_id/coverage.xml"
curl -fsS --max-time 30 "$base_url/api/coverage/runs/$run_id/coverage.xml" -o "$tmp_dir/download.xml"
cmp "$fixture" "$tmp_dir/download.xml"
echo "Dispatcher image $image stored and returned the original XML for $run_id"
