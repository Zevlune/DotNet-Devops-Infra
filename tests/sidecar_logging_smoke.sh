#!/usr/bin/env bash
set -euo pipefail

# Verify required identity fields, Dispatcher receipts, diagnostics, custom uploads, and console fallback.
image="${1:?usage: sidecar_logging_smoke.sh <local-demo-image>}"
container_id=""
denied_container_id=""
stub_pid=""
tmp_dir=""

cleanup() {
  local status=$?
  trap - EXIT
  if [[ -n "$stub_pid" ]]; then
    kill "$stub_pid" >/dev/null 2>&1 || true
    wait "$stub_pid" >/dev/null 2>&1 || true
  fi
  if [[ -n "$container_id" ]]; then
    docker stop "$container_id" >/dev/null 2>&1 || true
  fi
  if [[ -n "$denied_container_id" ]]; then
    docker stop "$denied_container_id" >/dev/null 2>&1 || true
  fi
  if [[ -n "$tmp_dir" ]]; then
    rm -rf -- "$tmp_dir" || true
  fi
  exit "$status"
}
trap cleanup EXIT

tmp_dir=$(mktemp -d)
upload_url='http://127.0.0.1:6200/api/coverage/ingest?token=log-canary'
service_uk='log-smoke'
environment='test'
issue_key='LOG-SMOKE-123'
expected_file_name="$service_uk~$environment~$issue_key.xml"
build_sha='0123456789abcdef0123456789abcdef01234567'
stub_port_file="$tmp_dir/stub.port"
stub_fields="$tmp_dir/stub.fields"

assert_error_json() {
  local body=$1
  local expected_trace=$2
  local expected_stage=$3
  local expected_upstream=$4
  local expected_error=$5
  python3 - "$body" "$expected_trace" "$expected_stage" "$expected_upstream" "$expected_error" <<'PY'
import json
import sys

path, expected_trace, expected_stage, expected_upstream, expected_error = sys.argv[1:]
with open(path, encoding="utf-8") as stream:
    payload = json.load(stream)

if payload.get("traceId") != expected_trace:
    raise SystemExit(f"Unexpected traceId: {payload!r}")
if payload.get("stage") != expected_stage:
    raise SystemExit(f"Unexpected stage: {payload!r}")
if expected_upstream and payload.get("upstreamStatusCode") != int(expected_upstream):
    raise SystemExit(f"Unexpected upstreamStatusCode: {payload!r}")
error_code = payload.get("errorCode")
if expected_error:
    if error_code != expected_error:
        raise SystemExit(f"Unexpected errorCode: {payload!r}")
elif not isinstance(error_code, str) or not error_code.strip():
    raise SystemExit(f"Missing errorCode: {payload!r}")
PY
}

python3 - "$stub_port_file" "$stub_fields" >"$tmp_dir/stub.log" 2>&1 <<'PY' &
import json
import sys
from email.parser import BytesParser
from email.policy import default
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

port_file, fields_file = sys.argv[1:]
expected_file_name = "log-smoke~test~LOG-SMOKE-123.xml"


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        body = self.rfile.read(length)
        parsed = urlparse(self.path)
        mode = parse_qs(parsed.query).get("mode", ["success"])[0]
        content_type = self.headers.get("Content-Type", "")
        names = []
        if content_type.lower().startswith("multipart/form-data"):
            message = BytesParser(policy=default).parsebytes(
                f"Content-Type: {content_type}\r\nMIME-Version: 1.0\r\n\r\n".encode("ascii") + body
            )
            for part in message.iter_parts():
                name = part.get_param("name", header="content-disposition")
                if name:
                    names.append(name)
        with open(fields_file, "a", encoding="utf-8") as stream:
            stream.write(json.dumps({"path": parsed.path, "mode": mode, "fields": sorted(names)}) + "\n")

        if parsed.path == "/api/coverage/ingest":
            if mode == "bad-status":
                payload = {"fileName": expected_file_name, "status": "failed"}
            elif mode == "bad-fileName":
                payload = {"fileName": "wrong.xml", "status": "received"}
            else:
                payload = {"fileName": expected_file_name, "status": "received"}
            status_code = 200
        elif parsed.path == "/custom-upload":
            payload = {"accepted": True}
            status_code = 200
        else:
            payload = {"error": "not found"}
            status_code = 404

        data = json.dumps(payload).encode("utf-8")
        self.send_response(status_code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, *_args):
        pass


server = ThreadingHTTPServer(("0.0.0.0", 0), Handler)
with open(port_file, "w", encoding="ascii") as stream:
    stream.write(str(server.server_address[1]))
server.serve_forever()
PY
stub_pid=$!
for _ in {1..50}; do
  [[ -s "$stub_port_file" ]] && break
  sleep 0.1
done
if [[ ! -s "$stub_port_file" ]]; then
  cat "$tmp_dir/stub.log" >&2
  echo "Upload receipt stub did not start" >&2
  exit 1
fi
stub_port=$(cat "$stub_port_file")

container_id=$(docker run --rm -d --pull=never \
  --add-host=host.docker.internal:host-gateway \
  -p 127.0.0.1::6200 -p 127.0.0.1::8080 \
  -e SERVICEUK=log-smoke -e ASPNETCORE_HTTP_PORTS=8080 \
  -e DOTNET_COVERAGE_INCLUDE_FILES=/app/CoverageSample.Api.dll \
  -e COVERAGE_UPLOAD_URL=http://127.0.0.1:1/obsolete "$image")
sidecar="http://$(docker port "$container_id" 6200/tcp)"
api="http://$(docker port "$container_id" 8080/tcp)"
curl -fsS --retry 15 --retry-delay 1 --retry-all-errors --max-time 5 "$api/health" -o /dev/null

# Keep a wrong, legacy COVERAGE_UPLOAD_URL set; /coverage must still require uploadUrl.
headers=$(curl -sS -D - -o /dev/null --max-time 15 "$sidecar/coverage" \
  -H 'Content-Type: application/json' \
  -d "{\"issueKey\":\"$issue_key\",\"buildSha\":\"$build_sha\",\"env\":\"$environment\",\"serviceUk\":\"$service_uk\",\"timeoutSeconds\":45}")
grep -qE '^HTTP/[0-9.]+ 400' <<< "$headers"

# The three identity fields are required and may not contain separators or path components.
missing_issue_headers="$tmp_dir/missing-issue.headers"
curl -sS -D "$missing_issue_headers" -o /dev/null --max-time 15 "$sidecar/coverage" \
  -H 'Content-Type: application/json' \
  -d "{\"uploadUrl\":\"$upload_url\",\"env\":\"$environment\",\"serviceUk\":\"$service_uk\"}"
grep -qE '^HTTP/[0-9.]+ 400' "$missing_issue_headers"

bad_identity_headers="$tmp_dir/bad-identity.headers"
curl -sS -D "$bad_identity_headers" -o /dev/null --max-time 15 "$sidecar/coverage" \
  -H 'Content-Type: application/json' \
  -d "{\"uploadUrl\":\"$upload_url\",\"issueKey\":\"$issue_key\",\"env\":\"$environment\",\"serviceUk\":\"bad~service\"}"
grep -qE '^HTTP/[0-9.]+ 400' "$bad_identity_headers"

# Send a real snapshot to the missing route and verify the JSON error and diagnostics.
upload_headers="$tmp_dir/upload.headers"
upload_body="$tmp_dir/upload.json"
curl -sS -D "$upload_headers" -o "$upload_body" --max-time 60 "$sidecar/coverage" \
  -H 'Content-Type: application/json' \
  -d "{\"uploadUrl\":\"$upload_url\",\"issueKey\":\"$issue_key\",\"buildSha\":\"$build_sha\",\"env\":\"$environment\",\"serviceUk\":\"$service_uk\",\"timeoutSeconds\":45}"
grep -qE '^HTTP/[0-9.]+ 502' "$upload_headers"
trace=$(awk 'tolower($1) == "x-trace-id:" {print $2}' "$upload_headers" | tr -d '\r')
[[ "$trace" =~ ^[a-f0-9]{32}$ ]]
assert_error_json "$upload_body" "$trace" upload 404 ""
logs=$(docker exec "$container_id" sh -c 'cat /coverage/logs/coverage-sidecar-*.log')
console=$(docker logs "$container_id" 2>&1)
if [[ "$logs" == *log-canary* || "$console" == *log-canary* ]]; then
  echo "Upload query leaked into logs" >&2
  exit 1
fi
events=$(grep -F "$trace" <<< "$logs")
console_events=$(grep -F "$trace" <<< "$console")
event_context=$(grep -F -A80 "$trace" <<< "$logs")
grep -Fq 'StatusCode=404' <<< "$events"
grep -Fq 'StatusCode=502' <<< "$events"
grep -Fq 'Stage=upload' <<< "$events"
grep -Fq 'Stage=upload' <<< "$console_events"
grep -Fq 'StatusCode=502' <<< "$console_events"
retained=$(grep -oE 'RetainedPath=/coverage/snapshots/coverage-[0-9a-f-]+\.xml' <<< "$events" | tail -n 1)
retained_path="${retained#RetainedPath=}"
retained_name="${retained_path##*/}"
docker exec "$container_id" test -s "$retained_path"
grep -Fq '/api/coverage/ingest' <<< "$event_context"
grep -Fq "serviceUk=$service_uk" <<< "$event_context"
grep -Fq "fileName=$retained_name" <<< "$event_context"
grep -Fq 'file=' <<< "$event_context"
grep -Fq "buildSha=$build_sha" <<< "$event_context"
grep -Fq "env=$environment" <<< "$event_context"
grep -Fq "issueKey=$issue_key" <<< "$event_context"
grep -Fq 'HttpRequestException' <<< "$event_context"
grep -Fq 'DispatcherUploadClient.UploadAsync' <<< "$event_context"
if grep -Fq 'reportType=' <<< "$event_context"; then
  echo "Removed reportType field unexpectedly reached upload logs" >&2
  exit 1
fi

# A Dispatcher receipt must confirm status=received and the canonical fileName.
success_url="http://host.docker.internal:$stub_port/api/coverage/ingest?mode=success"
success_body="$tmp_dir/success.json"
curl -fsS --max-time 60 "$sidecar/coverage" \
  -H 'Content-Type: application/json' \
  -d "{\"uploadUrl\":\"$success_url\",\"issueKey\":\"$issue_key\",\"buildSha\":\"$build_sha\",\"env\":\"$environment\",\"serviceUk\":\"$service_uk\",\"timeoutSeconds\":45}" \
  -o "$success_body"
python3 - "$success_body" "$expected_file_name" <<'PY'
import json
import sys

path, expected_file_name = sys.argv[1:]
with open(path, encoding="utf-8") as stream:
    payload = json.load(stream)
if payload != {"success": True, "fileName": expected_file_name}:
    raise SystemExit(f"Unexpected Sidecar success response: {payload!r}")
PY

bad_status_headers="$tmp_dir/bad-status.headers"
bad_status_body="$tmp_dir/bad-status.json"
curl -sS -D "$bad_status_headers" -o "$bad_status_body" --max-time 60 "$sidecar/coverage" \
  -H 'Content-Type: application/json' \
  -d "{\"uploadUrl\":\"http://host.docker.internal:$stub_port/api/coverage/ingest?mode=bad-status\",\"issueKey\":\"$issue_key\",\"buildSha\":\"$build_sha\",\"env\":\"$environment\",\"serviceUk\":\"$service_uk\",\"timeoutSeconds\":45}"
grep -qE '^HTTP/[0-9.]+ 502' "$bad_status_headers"
trace=$(awk 'tolower($1) == "x-trace-id:" {print $2}' "$bad_status_headers" | tr -d '\r')
assert_error_json "$bad_status_body" "$trace" upload "" invalid-receipt
grep -Fq 'unexpected-status' "$bad_status_body"

bad_name_headers="$tmp_dir/bad-name.headers"
bad_name_body="$tmp_dir/bad-name.json"
curl -sS -D "$bad_name_headers" -o "$bad_name_body" --max-time 60 "$sidecar/coverage" \
  -H 'Content-Type: application/json' \
  -d "{\"uploadUrl\":\"http://host.docker.internal:$stub_port/api/coverage/ingest?mode=bad-fileName\",\"issueKey\":\"$issue_key\",\"env\":\"$environment\",\"serviceUk\":\"$service_uk\",\"timeoutSeconds\":45}"
grep -qE '^HTTP/[0-9.]+ 502' "$bad_name_headers"
trace=$(awk 'tolower($1) == "x-trace-id:" {print $2}' "$bad_name_headers" | tr -d '\r')
assert_error_json "$bad_name_body" "$trace" upload "" invalid-receipt
grep -Fq 'fileName-mismatch' "$bad_name_body"

# Non-Dispatcher destinations remain usable with a plain 2xx response.
custom_body="$tmp_dir/custom.json"
curl -fsS --max-time 60 "$sidecar/coverage" \
  -H 'Content-Type: application/json' \
  -d "{\"uploadUrl\":\"http://host.docker.internal:$stub_port/custom-upload\",\"issueKey\":\"$issue_key\",\"env\":\"$environment\",\"serviceUk\":\"$service_uk\",\"timeoutSeconds\":45}" \
  -o "$custom_body"
python3 - "$custom_body" "$expected_file_name" <<'PY'
import json
import sys

path, expected_file_name = sys.argv[1:]
with open(path, encoding="utf-8") as stream:
    payload = json.load(stream)
if payload != {"success": True, "fileName": expected_file_name}:
    raise SystemExit(f"Unexpected custom upload response: {payload!r}")
PY

python3 - "$stub_fields" "$expected_file_name" <<'PY'
import json
import sys

path, _expected_file_name = sys.argv[1:]
with open(path, encoding="utf-8") as stream:
    records = [json.loads(line) for line in stream if line.strip()]
ingest_records = [
    record for record in records
    if record["path"] == "/api/coverage/ingest" and record["mode"] == "success"
]
if len(ingest_records) != 1:
    raise SystemExit(f"Unexpected stub ingest records: {records!r}")
expected_fields = ["buildSha", "env", "file", "issueKey", "serviceUk"]
if ingest_records[0]["fields"] != expected_fields:
    raise SystemExit(
        f"Unexpected multipart fields: expected {expected_fields!r}, got {ingest_records[0]['fields']!r}"
    )
PY

# A missing coverage session must fail during snapshot without reaching upload.
session_headers="$tmp_dir/session.headers"
session_body="$tmp_dir/session.json"
curl -sS -D "$session_headers" -o "$session_body" --max-time 15 "$sidecar/coverage" \
  -H 'Content-Type: application/json' \
  -d "{\"uploadUrl\":\"$upload_url\",\"serviceUk\":\"wrong-session\",\"env\":\"$environment\",\"issueKey\":\"$issue_key\",\"timeoutSeconds\":2}"
grep -qE '^HTTP/[0-9.]+ 502' "$session_headers"
trace=$(awk 'tolower($1) == "x-trace-id:" {print $2}' "$session_headers" | tr -d '\r')
[[ "$trace" =~ ^[a-f0-9]{32}$ ]]
assert_error_json "$session_body" "$trace" snapshot "" timeout
grep -Fq 'collect --session-id' "$session_body"
logs=$(docker exec "$container_id" sh -c 'cat /coverage/logs/coverage-sidecar-*.log')
console=$(docker logs "$container_id" 2>&1)
if [[ "$logs" == *log-canary* || "$console" == *log-canary* ]]; then
  echo "Upload query leaked into snapshot failure logs" >&2
  exit 1
fi
events=$(grep -F "$trace" <<< "$logs")
console_events=$(grep -F "$trace" <<< "$console")
event_context=$(grep -F -A80 "$trace" <<< "$logs")
console_context=$(grep -F -A80 "$trace" <<< "$console")
grep -Fq 'Stage=snapshot' <<< "$events"
grep -Fq 'collect --session-id' <<< "$event_context"
grep -Fq 'Stage=snapshot' <<< "$console_events"
grep -Fq 'collect --session-id' <<< "$console_context"
if grep -Fq 'Stage=upload' <<< "$events" || grep -Fq 'Stage=upload' <<< "$console_events"; then
  echo "Missing session unexpectedly reached upload for $trace" >&2
  exit 1
fi

# A container user unable to create the configured log file must stay healthy on console logs.
denied_log_path=/opt/coverage-sidecar/denied/sidecar-.log
denied_container_id=$(docker run --rm -d --pull=never --user 1654:1654 -p 127.0.0.1::6200 \
  -e COVERAGE_SIDECAR_LOG_PATH="$denied_log_path" \
  "$image" dotnet /opt/coverage-sidecar/Coverage.Sidecar.dll)
denied_sidecar="http://$(docker port "$denied_container_id" 6200/tcp)"
curl -fsS --retry 15 --retry-delay 1 --retry-all-errors --max-time 5 "$denied_sidecar/health" -o /dev/null
headers=$(curl -sS -D - -o /dev/null --max-time 10 "$denied_sidecar/coverage" \
  -H 'Content-Type: application/json' \
  -d "{\"uploadUrl\":\"$upload_url\",\"env\":\"$environment\",\"issueKey\":\"$issue_key\"}")
grep -qE '^HTTP/[0-9.]+ 400' <<< "$headers"
trace=$(awk 'tolower($1) == "x-trace-id:" {print $2}' <<< "$headers" | tr -d '\r')
[[ "$trace" =~ ^[a-f0-9]{32}$ ]]
console=$(docker logs "$denied_container_id" 2>&1)
if [[ "$console" == *log-canary* ]]; then
  echo "Upload query leaked into console fallback logs" >&2
  exit 1
fi
grep -Fq 'FileLogging=disabled' <<< "$console"
grep -Fq "$denied_log_path" <<< "$console"
console_events=$(grep -F "$trace" <<< "$console")
grep -Fq 'StatusCode=400' <<< "$console_events"

echo "Verified Sidecar logging smoke scenarios"
