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
  -F "file=@$fixture;type=application/xml" -F serviceUk=coverage-sample -F env=smoke -F issueKey=REQ-123 \
  -o "$tmp_dir/ingest.json"

name="coverage-sample~smoke~REQ-123"
python3 - "$tmp_dir/ingest.json" "$name" <<'PYTHON'
import json, sys
with open(sys.argv[1], encoding="utf-8") as stream:
    receipt = json.load(stream)
if receipt != {"status": "received", "fileName": sys.argv[2] + ".xml"}:
    raise SystemExit(f"Unexpected ingest response: {receipt!r}")
PYTHON
cmp "$fixture" "$tmp_dir/data/$name.xml"
test -s "$tmp_dir/data/$name.json"
curl -fsS --max-time 30 "$base_url/api/coverage/reports/$name.json" -o "$tmp_dir/report.json"
python3 - "$tmp_dir/report.json" "$name" <<'PYTHON'
import json, sys

with open(sys.argv[1], encoding="utf-8") as stream:
    report = json.load(stream)

expected_keys = {
    "fileName",
    "status",
    "serviceUk",
    "env",
    "issueKey",
    "buildSha",
    "receivedAt",
    "reportUrl",
    "result",
}
if set(report) != expected_keys:
    raise SystemExit(f"Unexpected report keys: {sorted(report)!r}")

expected = {
    "fileName": sys.argv[2] + ".xml",
    "status": "received",
    "serviceUk": "coverage-sample",
    "env": "smoke",
    "issueKey": "REQ-123",
    "buildSha": "",
    "reportUrl": None,
    "result": None,
}
for field, value in expected.items():
    if report.get(field) != value:
        raise SystemExit(f"Unexpected report {field}: expected {value!r}, got {report.get(field)!r}")
if not isinstance(report.get("receivedAt"), str) or not report["receivedAt"]:
    raise SystemExit(f"Unexpected report receivedAt: {report.get('receivedAt')!r}")
PYTHON
curl -fsS --max-time 30 "$base_url/api/coverage/reports/$name.xml" -o "$tmp_dir/download.xml"
cmp "$fixture" "$tmp_dir/download.xml"
echo "Dispatcher image $image stored and returned the original XML for $name"
