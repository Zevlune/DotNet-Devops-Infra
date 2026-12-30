#!/usr/bin/env python3
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET
from pathlib import Path

API_URL = "http://127.0.0.1:5080"
SIDECAR_URL = "http://127.0.0.1:6200"
DISPATCHER_URL = "http://127.0.0.1:8080"
DEFAULT_UPLOAD_URL = "http://dispatcher:8080/api/coverage/ingest"
DEFAULT_ISSUE_KEY = "DEMO-VERIFY"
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
    if len(sys.argv) > 3:
        print("usage: upload-snapshot.py [issueKey] [uploadUrl]", file=sys.stderr)
        return 2

    issue_key = sys.argv[1].strip() if len(sys.argv) >= 2 else DEFAULT_ISSUE_KEY
    if not issue_key:
        print("issueKey must not be empty", file=sys.stderr)
        return 2

    upload_url = sys.argv[2].strip() if len(sys.argv) == 3 else DEFAULT_UPLOAD_URL
    if not upload_url:
        print("uploadUrl must not be empty", file=sys.stderr)
        return 2

    service_uk = (os.environ.get("SERVICEUK") or "").strip() or "coverage-sample"
    environment = (os.environ.get("ENV") or "").strip() or "demo"
    report_name = f"{service_uk}~{environment}~{issue_key}"
    encoded_name = urllib.parse.quote(report_name, safe="")

    request("GET", f"{API_URL}/greet/Alice")

    snapshot_request = {
        "uploadUrl": upload_url,
        "serviceUk": service_uk,
        "env": environment,
        "issueKey": issue_key,
    }
    snapshot = json.loads(
        request(
            "POST",
            f"{SIDECAR_URL}/coverage",
            data=json.dumps(snapshot_request).encode("utf-8"),
            headers={"Content-Type": "application/json", "Accept": "application/json"},
        ),
    )
    if snapshot.get("success") is not True or snapshot.get("fileName") != f"{report_name}.xml":
        raise ValueError(f"Unexpected Sidecar response: {snapshot!r}")

    report_url = f"{DISPATCHER_URL}/api/coverage/reports/{encoded_name}.json"
    report = json.loads(request("GET", report_url))
    expected_values = {
        "fileName": f"{report_name}.xml",
        "status": "received",
        "serviceUk": service_uk,
        "env": environment,
        "issueKey": issue_key,
    }
    for field, expected in expected_values.items():
        if report.get(field) != expected:
            raise ValueError(f"Dispatcher {field} mismatch: expected {expected!r}, got {report.get(field)!r}")
    if not isinstance(report.get("receivedAt"), str) or not report["receivedAt"]:
        raise ValueError("Dispatcher report did not contain receivedAt")
    if "buildSha" not in report or "reportUrl" not in report or "result" not in report:
        raise ValueError("Dispatcher report did not contain the expected optional fields")

    xml_bytes = request("GET", f"{DISPATCHER_URL}/api/coverage/reports/{encoded_name}.xml")
    validate_cobertura(xml_bytes)

    repo = Path(__file__).resolve().parents[3]
    storage = repo / (os.environ.get("COVERAGE_STORAGE_ROOT_DIR") or "coverage-data")
    output_path = storage / f"{report_name}.xml"
    if output_path.read_bytes() != xml_bytes:
        raise ValueError("Downloaded XML differs from the mounted file")
    print(f"fileName: {report_name}.xml")
    print(f"fileSize: {len(xml_bytes)}")
    print(f"savedPath: {output_path.as_posix()}")


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (AssertionError, OSError, RuntimeError, ValueError, ET.ParseError) as exc:
        print(f"error: {exc}", file=sys.stderr)
        sys.exit(1)
