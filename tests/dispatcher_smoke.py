#!/usr/bin/env python3
import argparse
import json
import os
import shutil
import socket
import subprocess
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


ISSUE_KEY = "REQ-123"
SERVICE_UK = "smoke-service"
ENV = "dev"
NAME = f"{SERVICE_UK}~{ENV}~{ISSUE_KEY}"
REPOSITORY = "org/repo"
PR_NUMBER = 7
GITHUB_TOKEN = "dummy-token"

SOURCE_SHA = "a" * 40
INITIAL_BASE_SHA = "b" * 40
FIRST_PARENT_SHA = "c" * 40
MERGED_BASE_SHA = "d" * 40
MERGE_SHA = "e" * 40
HEAD_REF = f"feature/{ISSUE_KEY}"

COVERAGE_XML = b"""<?xml version="1.0" encoding="utf-8"?>
<coverage line-rate="0.5" branch-rate="0" version="1.0">
  <packages>
    <package name="Smoke" line-rate="0.5" branch-rate="0">
      <classes>
        <class name="Foo" filename="Foo.cs" line-rate="0.5" branch-rate="0">
          <lines>
            <line number="11" hits="1" />
            <line number="12" hits="0" />
          </lines>
        </class>
      </classes>
    </package>
  </packages>
</coverage>
"""

FOO_PATCH = """@@ -10,2 +10,4 @@
 keep-one
+var first = Covered();
+var second = Uncovered();
 keep-two
"""


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


OPENER = urllib.request.build_opener(
    urllib.request.ProxyHandler({}),
    NoRedirect(),
)


class StubState:
    def __init__(self):
        self.merged = False
        self.single_parent = False
        self.additions = 2
        self.commits = 2

    def resolve_sha(self, ref):
        if ref == HEAD_REF:
            return SOURCE_SHA
        if ref == "main":
            return MERGED_BASE_SHA if self.merged else INITIAL_BASE_SHA
        known = {
            SOURCE_SHA,
            INITIAL_BASE_SHA,
            FIRST_PARENT_SHA,
            MERGED_BASE_SHA,
            MERGE_SHA,
        }
        return ref.lower() if ref.lower() in known else None

    def parents(self, sha):
        return {
            SOURCE_SHA: [INITIAL_BASE_SHA],
            INITIAL_BASE_SHA: [],
            FIRST_PARENT_SHA: [INITIAL_BASE_SHA],
            MERGED_BASE_SHA: [FIRST_PARENT_SHA],
            MERGE_SHA: [FIRST_PARENT_SHA] if self.single_parent else [FIRST_PARENT_SHA, SOURCE_SHA],
        }.get(sha, [])


class StubHandler(BaseHTTPRequestHandler):
    def log_message(self, fmt, *args):
        pass

    def send_json(self, status, payload):
        body = json.dumps(payload, separators=(",", ":")).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        if self.headers.get("Authorization") != f"Bearer {GITHUB_TOKEN}":
            self.send_json(401, {"message": "Bad credentials"})
            return

        state = self.server.stub_state
        path = urllib.parse.urlsplit(self.path).path
        prefix = f"/repos/{REPOSITORY}/"
        if not path.startswith(prefix):
            self.send_json(404, {"message": "Not Found"})
            return

        route = path[len(prefix):]
        if route == f"pulls/{PR_NUMBER}":
            base_sha = MERGED_BASE_SHA if state.merged else INITIAL_BASE_SHA
            self.send_json(
                200,
                {
                    "number": PR_NUMBER,
                    "state": "closed" if state.merged else "open",
                    "merged": state.merged,
                    "commits": state.commits,
                    "merge_commit_sha": MERGE_SHA if state.merged else None,
                    "title": f"{ISSUE_KEY} coverage change",
                    "head": {
                        "ref": HEAD_REF,
                        "sha": SOURCE_SHA,
                        "repo": {"full_name": REPOSITORY},
                    },
                    "base": {
                        "ref": "main",
                        "sha": base_sha,
                        "repo": {"full_name": REPOSITORY},
                    },
                },
            )
            return

        if route.startswith("commits/"):
            ref = urllib.parse.unquote(route[len("commits/"):])
            sha = state.resolve_sha(ref)
            if sha is None:
                self.send_json(404, {"message": "Not Found"})
                return
            self.send_json(
                200,
                {
                    "sha": sha,
                    "commit": {"message": f"{ISSUE_KEY} {sha[:7]}"},
                    "parents": [{"sha": parent} for parent in state.parents(sha)],
                },
            )
            return

        if route.startswith("compare/"):
            refs = urllib.parse.unquote(route[len("compare/"):])
            if "..." not in refs:
                self.send_json(404, {"message": "Not Found"})
                return
            base_ref, head_ref = refs.split("...", 1)
            base_sha = state.resolve_sha(base_ref)
            head_sha = state.resolve_sha(head_ref)
            if base_sha is None or head_sha is None:
                self.send_json(404, {"message": "Not Found"})
                return
            self.send_json(
                200,
                {
                    "status": "ahead",
                    "ahead_by": 1,
                    "behind_by": 0,
                    "total_commits": 1,
                    "base_commit": {"sha": base_sha},
                    "merge_base_commit": {"sha": base_sha},
                    "head_commit": {"sha": head_sha},
                    "commits": [{"sha": head_sha}],
                    "files": [
                        {
                            "filename": "Foo.cs",
                            "status": "modified",
                            "additions": state.additions,
                            "deletions": 0,
                            "changes": 2,
                            "patch": FOO_PATCH,
                        }
                    ],
                },
            )
            return

        self.send_json(404, {"message": "Not Found"})


def http_request(method, url, data=None, content_type=None, timeout=10):
    headers = {}
    if content_type:
        headers["Content-Type"] = content_type
    request = urllib.request.Request(
        url,
        data=data,
        headers=headers,
        method=method,
    )
    try:
        with OPENER.open(request, timeout=timeout) as response:
            return response.status, response.read()
    except urllib.error.HTTPError as error:
        return error.code, error.read()


def post_json(url, payload):
    data = json.dumps(payload, separators=(",", ":")).encode("utf-8")
    return http_request("POST", url, data, "application/json")


def expect_json(result, label):
    status, body = result
    if status != 200:
        raise AssertionError(
            f"{label} returned HTTP {status}: {body.decode('utf-8', errors='replace')}"
        )
    return json.loads(body.decode("utf-8"))


def multipart_ingest_body(sha=SOURCE_SHA, issue=ISSUE_KEY, xml=COVERAGE_XML):
    boundary = "----dispatcher-smoke-boundary"
    parts = [
        (
            f'--{boundary}\r\n'
            'Content-Disposition: form-data; name="file"; filename="coverage.xml"\r\n'
            "Content-Type: application/xml\r\n\r\n"
        ).encode("utf-8")
        + xml
        + b"\r\n"
    ]
    fields = (
        ("issueKey", issue),
        ("serviceUk", SERVICE_UK),
        ("env", ENV),
        ("buildSha", sha),
    )
    for name, value in fields:
        if value is None:
            continue
        parts.append(
            (
                f'--{boundary}\r\n'
                f'Content-Disposition: form-data; name="{name}"\r\n\r\n'
                f"{value}\r\n"
            ).encode("utf-8")
        )
    parts.append(f"--{boundary}--\r\n".encode("utf-8"))
    return b"".join(parts), f"multipart/form-data; boundary={boundary}"


def free_loopback_port():
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
        listener.bind(("127.0.0.1", 0))
        return listener.getsockname()[1]


def isolated_env(root, storage_root, dispatcher_url, github_base):
    env = {
        "PATH": os.environ.get("PATH", os.defpath),
        "HOME": str(root / "home"),
        "TMPDIR": str(root / "tmp"),
        "DOTNET_CLI_HOME": str(root / "dotnet-home"),
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "DOTNET_NOLOGO": "1",
        "DOTNET_ENVIRONMENT": "Production",
        "ASPNETCORE_ENVIRONMENT": "Production",
        "ASPNETCORE_URLS": dispatcher_url,
        "NO_PROXY": "127.0.0.1,localhost",
        "no_proxy": "127.0.0.1,localhost",
        "COVERAGE_STORAGE_ROOT": str(storage_root),
        "COVERAGE_ALLOW_INSECURE_LOOPBACK_HTTP": "true",
        "COVERAGE_MAX_UPLOAD_BYTES": "1048576",
        "COVERAGE_PATH_PREFIX": "",
        "COVERAGE_PUBLIC_BASE_URL": "",
        "GITHUB_API_BASE": github_base,
        "GITHUB_API_ALLOWED_HOSTS": "127.0.0.1",
        "GITHUB_TOKEN": GITHUB_TOKEN,
        "GITLAB_API_BASE": github_base,
        "GITLAB_API_ALLOWED_HOSTS": "127.0.0.1",
        "GITLAB_TOKEN": GITHUB_TOKEN,
        "COVERAGE_NOTIFY_EMAIL_ENABLED": "false",
        "COVERAGE_NOTIFY_DINGTALK_ENABLED": "false",
        "COVERAGE_NOTIFY_WECOM_ENABLED": "false",
        "COVERAGE_S3_ENDPOINT": "",
        "COVERAGE_S3_BUCKET": "",
        "COVERAGE_S3_REGION": "",
        "COVERAGE_S3_ACCESS_KEY_ID": "",
        "COVERAGE_S3_SECRET_ACCESS_KEY": "",
    }
    for key in ("DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64"):
        if os.environ.get(key):
            env[key] = os.environ[key]
    return env


def stop_process(process):
    if process is None or process.poll() is not None:
        return
    process.terminate()
    try:
        process.wait(timeout=5)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait(timeout=5)


def start_dispatcher(dotnet, dll, root, storage_root, github_base, log_name):
    port = free_loopback_port()
    base_url = f"http://127.0.0.1:{port}"
    log_path = root / log_name
    with log_path.open("wb") as log:
        process = subprocess.Popen(
            [dotnet, str(dll), "--urls", base_url],
            cwd=str(root),
            env=isolated_env(root, storage_root, base_url, github_base),
            stdout=log,
            stderr=subprocess.STDOUT,
        )

    deadline = time.monotonic() + 20
    try:
        while time.monotonic() < deadline:
            if process.poll() is not None:
                break
            try:
                if http_request("GET", f"{base_url}/health", timeout=0.5)[0] == 200:
                    return process, base_url
            except (OSError, urllib.error.URLError):
                pass
            time.sleep(0.1)
    except BaseException:
        stop_process(process)
        raise

    stop_process(process)
    reason = (
        f"exited with code {process.returncode}"
        if process.poll() is not None
        else "health check timed out"
    )
    log_text = log_path.read_text(encoding="utf-8", errors="replace")
    raise RuntimeError(f"Dispatcher {reason}; log:\n{log_text}")


def compare_payload(env=ENV, build_sha=SOURCE_SHA):
    return {
        "issueKey": ISSUE_KEY,
        "serviceUk": SERVICE_UK,
        "env": env,
        "buildSha": build_sha,
        "repository": REPOSITORY,
        "pullRequestNumber": PR_NUMBER,
    }


def main():
    parser = argparse.ArgumentParser(description="Run the Dispatcher loopback smoke test.")
    parser.add_argument("dispatcher_dll", type=Path)
    args = parser.parse_args()

    dll = args.dispatcher_dll.resolve()
    if not dll.is_file():
        parser.error(f"Dispatcher dll not found: {dll}")
    dotnet = shutil.which("dotnet")
    if not dotnet:
        parser.error("dotnet was not found on PATH")

    with tempfile.TemporaryDirectory(prefix="dispatcher-smoke-") as temp_dir:
        root = Path(temp_dir)
        for name in ("home", "dotnet-home", "tmp", "data"):
            (root / name).mkdir()
        storage_root = root / "data"

        server = ThreadingHTTPServer(("127.0.0.1", 0), StubHandler)
        server.stub_state = StubState()
        stub_thread = threading.Thread(target=server.serve_forever, daemon=True)
        stub_thread.start()
        github_base = f"http://127.0.0.1:{server.server_address[1]}"

        process = None
        try:
            process, base_url = start_dispatcher(
                dotnet,
                dll,
                root,
                storage_root,
                github_base,
                "dispatcher-1.log",
            )

            body, content_type = multipart_ingest_body()
            ingest = expect_json(
                http_request(
                    "POST",
                    f"{base_url}/api/coverage/ingest",
                    body,
                    content_type,
                ),
                "ingest",
            )
            assert ingest == {"fileName": NAME + ".xml", "status": "received"}
            assert {p.name for p in storage_root.iterdir()} == {NAME + ".xml", NAME + ".json"}
            for invalid in (None, "", " ", ".", "..", "../bad", "a~b", "a/b", "中" * 70):
                data, mime = multipart_ingest_body(issue=invalid)
                assert http_request("POST", f"{base_url}/api/coverage/ingest", data, mime)[0] == 400

            stop_process(process)
            process, base_url = start_dispatcher(
                dotnet,
                dll,
                root,
                storage_root,
                github_base,
                "dispatcher-2.log",
            )

            identity = {"issueKey": ISSUE_KEY, "serviceUk": SERVICE_UK, "env": ENV}
            assert post_json(f"{base_url}/api/coverage/compare", identity)[0] == 400
            compared = expect_json(
                post_json(f"{base_url}/api/coverage/compare", compare_payload()),
                "compare PR",
            )
            result = compared["result"]
            assert compared.get("fileName") == NAME + ".xml"
            assert result["pullRequestNumber"] == PR_NUMBER
            assert result["sourceSha"] == SOURCE_SHA
            assert result["targetSha"] == INITIAL_BASE_SHA
            assert result["changedLines"] == 2
            assert result["coveredChangedLines"] == 1
            assert result["trusted"] is False
            assert "coverageRate" in result and result["coverageRate"] is None
            assert result["observedCoverageRate"] == 0.5

            server.stub_state.merged = True
            merged = expect_json(
                post_json(f"{base_url}/api/coverage/compare", compare_payload()),
                "compare merged PR",
            )
            merged_result = merged["result"]
            assert merged.get("fileName") == NAME + ".xml"
            assert merged_result["pullRequestNumber"] == PR_NUMBER
            assert merged_result["sourceSha"] == SOURCE_SHA
            assert merged_result["targetSha"] == FIRST_PARENT_SHA
            assert merged_result["targetSha"] != MERGED_BASE_SHA

            wrong_env_status, _ = post_json(
                f"{base_url}/api/coverage/compare",
                compare_payload(env="wrong-env"),
            )
            assert wrong_env_status == 404

            wrong_sha_status, _ = post_json(
                f"{base_url}/api/coverage/compare",
                compare_payload(build_sha="f" * 40),
            )
            assert wrong_sha_status == 404

            api = f"{base_url}/api/coverage"
            compare = f"{api}/compare"
            report = f"{api}/reports/{NAME}"
            retried = expect_json(post_json(compare, compare_payload()), "retry compare")
            retried_result = retried["result"]
            assert retried.get("fileName") == NAME + ".xml"
            assert retried_result["pullRequestNumber"] == PR_NUMBER
            assert retried_result["targetSha"] == FIRST_PARENT_SHA
            assert retried_result["observedCoverageRate"] == 0.5

            assert http_request("GET", report + ".xml") == (200, COVERAGE_XML)
            assert http_request("GET", report + ".html")[0] == 200
            assert expect_json(http_request("GET", report + ".json"), "status")["result"] == retried_result
            for key in identity:
                assert post_json(compare, {**compare_payload(), key: "other"})[0] == 404
                assert post_json(compare, {**compare_payload(), key: ""})[0] == 400
            for bad in ({"source": "main"}, {"repositorySubdirectory": "../bad"}, {"issueKey": "z" * 513}):
                assert post_json(compare, {**compare_payload(), **bad})[0] == 400

            # Replace the XML and invalidate the previous comparison for this identity.
            replacement = COVERAGE_XML.replace(b'Smoke', b'Merge')
            body, content_type = multipart_ingest_body(MERGE_SHA, xml=replacement)
            assert expect_json(http_request("POST", f"{api}/ingest", body, content_type), "merge ingest") == ingest
            assert http_request("GET", report + ".xml") == (200, replacement)
            assert http_request("GET", report + ".html")[0] == 404
            assert {p.name for p in storage_root.iterdir()} == {NAME + ".xml", NAME + ".json"}
            current = expect_json(http_request("GET", report + ".json"), "replacement")
            assert current["status"] == "received" and current["buildSha"] == MERGE_SHA
            assert current["result"] is None and current["reportUrl"] is None
            latest = compare_payload()
            del latest["buildSha"]
            response = expect_json(post_json(compare, latest), "merge build")
            assert response["fileName"] == ingest["fileName"]
            assert response["result"]["sourceSha"] == MERGE_SHA
            assert response["result"]["targetSha"] == FIRST_PARENT_SHA
            assert response["result"]["observedCoverageRate"] == 0.5
            assert b"50.00%" in http_request("GET", base_url + response["reportUrl"])[1]
            assert post_json(compare, compare_payload())[0] == 404

            server.stub_state.single_parent = True
            ambiguous = expect_json(post_json(compare, latest), "ambiguous merge")["result"]
            assert ambiguous["observedCoverageRate"] is None and not ambiguous["trusted"]
            assert any("single-parent" in error for error in ambiguous["errors"])
            server.stub_state.commits = 1
            single = expect_json(post_json(compare, latest), "single commit merge")["result"]
            assert single["observedCoverageRate"] == 0.5
            server.stub_state.additions = 3
            partial = expect_json(post_json(compare, latest), "truncated patch")["result"]
            assert partial["observedCoverageRate"] is None
            assert any("additions" in error for error in partial["errors"])
            server.stub_state.additions = 2
            del latest["pullRequestNumber"]
            manual = dict(latest, source=MERGE_SHA, target=FIRST_PARENT_SHA, provider="github")
            direct = expect_json(post_json(compare, manual), "explicit commits")["result"]
            assert direct["observedCoverageRate"] == 0.5 and direct["pullRequest"] is None, direct["errors"]

            invalid_xml = body.replace(b"</coverage>", b"")
            assert http_request("POST", f"{api}/ingest", invalid_xml, content_type)[0] == 400
            assert http_request("GET", report + ".xml") == (200, replacement)
            assert http_request("GET", report + ".html")[0] == 200
            unbound, content_type = multipart_ingest_body(None)
            expect_json(http_request("POST", f"{api}/ingest", unbound, content_type), "upload without SHA")
            bound = expect_json(post_json(compare, dict(manual, buildSha=MERGE_SHA)), "bind SHA")
            assert bound["result"]["observedCoverageRate"] == 0.5
            assert expect_json(http_request("GET", report + ".json"), "after binding")["buildSha"] == MERGE_SHA
            assert post_json(compare, compare_payload())[0] == 404
            wrong, content_type = multipart_ingest_body("f" * 40)
            expect_json(http_request("POST", f"{api}/ingest", wrong, content_type), "unrelated build")
            unrelated = expect_json(post_json(compare, compare_payload(build_sha="f" * 40)), "wrong PR")["result"]
            assert unrelated["observedCoverageRate"] is None
            assert any("does not match" in error for error in unrelated["errors"])
            for file in storage_root.rglob("*"):
                if file.is_file():
                    assert GITHUB_TOKEN.encode() not in file.read_bytes()
        finally:
            stop_process(process)
            server.shutdown()
            server.server_close()
            stub_thread.join(timeout=5)

    print("dispatcher smoke passed")


if __name__ == "__main__":
    main()
