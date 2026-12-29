#!/usr/bin/env bash
set -euo pipefail

# Send a real snapshot to a missing route in this disposable demo container.
image="${1:?usage: sidecar_logging_smoke.sh <local-demo-image>}"
container_id=$(docker run --rm -d --pull=never -p 127.0.0.1::6200 -p 127.0.0.1::8080 \
  -e SERVICEUK=log-smoke -e ASPNETCORE_HTTP_PORTS=8080 \
  -e DOTNET_COVERAGE_INCLUDE_FILES=/app/CoverageSample.Api.dll \
  -e COVERAGE_UPLOAD_URL='http://127.0.0.1:6200/api/coverage/ingest?token=log-canary' "$image")
trap 'docker stop "$container_id" >/dev/null' EXIT
sidecar="http://$(docker port "$container_id" 6200/tcp)"
api="http://$(docker port "$container_id" 8080/tcp)"
curl -fsS --retry 15 --retry-delay 1 --retry-all-errors --max-time 5 "$api/health" -o /dev/null

headers=$(curl -sS -D - -o /dev/null --max-time 60 "$sidecar/coverage" \
  -H 'Content-Type: application/json' -d '{"serviceUk":"log-smoke","env":"test","timeoutSeconds":45}')
grep -q '^HTTP/1.1 502' <<< "$headers"
trace=$(awk 'tolower($1) == "x-trace-id:" {print $2}' <<< "$headers" | tr -d '\r')
[[ "$trace" =~ ^[a-f0-9]{32}$ ]]
logs=$(docker exec "$container_id" sh -c 'cat /coverage/logs/coverage-sidecar-*.log')
console=$(docker logs "$container_id" 2>&1)
if [[ "$logs" == *log-canary* || "$console" == *log-canary* ]]; then
  echo "Upload query leaked into logs" >&2
  exit 1
fi
events=$(grep -F "$trace" <<< "$logs")
grep -Fq 'StatusCode=404' <<< "$events"
grep -Fq 'Stage=upload' <<< "$events"
grep -Fq 'Stage=upload' <<< "$console"
retained=$(grep -oE 'RetainedPath=/coverage/snapshots/coverage-[0-9a-f-]+\.xml' <<< "$events")
docker exec "$container_id" test -s "${retained#RetainedPath=}"
echo "Verified Sidecar failure logs and retained XML for $trace"
