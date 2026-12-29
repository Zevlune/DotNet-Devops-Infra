#!/usr/bin/env python3
import json
import os
import re
import sys
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET
from pathlib import Path

API_URL = "http://127.0.0.1:5080"
SIDECAR_URL = "http://127.0.0.1:6200"
DISPATCHER_URL = "http://127.0.0.1:8080"
TIMEOUT_SECONDS = 180


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


# Keep local verification requests on loopback.
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect())


def request(method, url, *, data=None, headers=None):
    req = urllib.request.Request(url, data=data, headers=headers or {}, method=method)
    try:
        with opener.open(req, timeout=TIMEOUT_SECONDS) as response:
            if trace_id := response.headers.get("X-Trace-Id"):
                print(f"X-Trace-Id: {trace_id}")
            return response.read()
    except urllib.error.HTTPError as exc:
        detail = exc.read(500).decode("utf-8", "replace")
        trace_id = exc.headers.get("X-Trace-Id")
        trace = f" X-Trace-Id={trace_id}" if trace_id else ""
        raise RuntimeError(f"{method} {url} failed: HTTP {exc.code}{trace}: {detail}") from None


def validate_cobertura(xml_bytes):
    root = ET.fromstring(xml_bytes)
    if root.tag != "coverage":
        raise ValueError("Expected Cobertura XML")
    for clazz in root.iter("class"):
        filename = clazz.get("filename", "").replace("\\", "/")
        if filename.rsplit("/", 1)[-1] == "GreetingService.cs":
            if any(int(line.get("hits", "0")) > 0 for line in clazz.iter("line")):
                return
    raise ValueError("No hit found for GreetingService.cs")


def main():
    if len(sys.argv) > 2:
        print("usage: upload-snapshot.py [issueKey]", file=sys.stderr)
        return 2

    issue_key = sys.argv[1].strip() if len(sys.argv) == 2 else ""
    service_uk = os.environ.get("SERVICEUK") or "coverage-sample"
    environment = os.environ.get("ENV") or "demo"

    request("GET", f"{API_URL}/greet/Alice")

    snapshot_request = {
        "serviceUk": service_uk,
        "env": environment,
        "reportType": "incremental",
    }
    if issue_key:
        snapshot_request["issueKey"] = issue_key
    snapshot = json.loads(
        request(
            "POST",
            f"{SIDECAR_URL}/coverage",
            data=json.dumps(snapshot_request).encode("utf-8"),
            headers={"Content-Type": "application/json", "Accept": "application/json"},
        ),
    )
    run_id = snapshot.get("runId")
    if not isinstance(run_id, str) or not re.fullmatch(r"[0-9a-f]{32}", run_id):
        raise AssertionError("Sidecar response did not contain runId")
    run_url = f"{DISPATCHER_URL}/api/coverage/runs/{run_id}"

    run = json.loads(request("GET", run_url))
    expected_values = {
        "runId": run_id,
        "status": "received",
        "reportType": "Incremental",
        "serviceUk": service_uk,
        "env": environment,
        "issueKey": issue_key,
    }
    for field, expected in expected_values.items():
        if run.get(field) != expected:
            raise ValueError(f"Dispatcher {field} mismatch: expected {expected!r}, got {run.get(field)!r}")

    xml_bytes = request("GET", f"{run_url}/coverage.xml")
    validate_cobertura(xml_bytes)

    repo = Path(__file__).resolve().parents[3]
    storage = repo / (os.environ.get("COVERAGE_STORAGE_ROOT_DIR") or "coverage-data")
    output_path = storage / "runs" / run_id / "coverage.xml"
    if output_path.read_bytes() != xml_bytes:
        raise ValueError("Downloaded XML differs from the mounted file")
    print(f"runId: {run_id}")
    print(f"fileSize: {len(xml_bytes)}")
    print(f"savedPath: {output_path.as_posix()}")


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (AssertionError, OSError, RuntimeError, ValueError, ET.ParseError) as exc:
        print(f"error: {exc}", file=sys.stderr)
        sys.exit(1)
