"""Exercise the actual HTTP service with local Jira, Slack, GitHub, and model substitutes."""

import base64
from contextlib import contextmanager
import hashlib
import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import re
import socket
import subprocess
import tempfile
import threading
import time
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode
from urllib.request import Request, urlopen


ROOT = Path(__file__).resolve().parents[1]
DLL = ROOT / "src/Saadi/bin/Release/net10.0/Saadi.dll"
API_KEY = "local-smoke-test-key-not-a-real-credential"
SIGNING_SECRET = "local-smoke-signing-secret"
AUTH = {"Authorization": f"Bearer {API_KEY}"}
COMMIT = "1" * 40
TREE = "2" * 40
PATCHED_COMMIT = "3" * 40
FILE = "src/Orders.cs"
SOURCE = "class Orders {\n  bool Loading => true;\n}\n"


class Upstream(BaseHTTPRequestHandler):
    requests = []
    changes = []
    messages = []
    model_calls = []
    bad_patch = False
    move_base = False
    stale = False

    def log_message(self, *_):
        pass

    def do_GET(self):
        self.route()

    def do_POST(self):
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            chunks = []
            while (size := int(self.rfile.readline().split(b";", 1)[0], 16)):
                chunks.append(self.rfile.read(size))
                self.rfile.read(2)
            self.rfile.readline()
            data = b"".join(chunks)
        else:
            data = self.rfile.read(int(self.headers.get("Content-Length", "0")))
        self.route(json.loads(data) if data else None)

    def route(self, body=None):
        self.requests.append((self.command, self.path))
        status, payload = self.answer(body)
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(json.dumps(payload).encode())

    def answer(self, body):
        path = self.path
        if path.startswith("/rest/api/3/issue/APP-123?"):
            if self.headers.get("Authorization") != "Basic " + base64.b64encode(b"bot@example.com:fake-jira-token").decode():
                return 401, {}
            return 200, {"fields": {
                "summary": "Orders never finish loading",
                "description": {"type": "doc", "content": [{"type": "paragraph", "content": [{"type": "text", "text": "No results"}]}]},
                "comment": {"comments": [{"body": "Started after the last change"}]},
            }}
        if path.startswith("/repos/") and self.headers.get("Authorization") != "Bearer fake-github-token":
            return 401, {}
        if path in ("/repos/example/orders", "/repos/example/wiki"):
            return 200, {"default_branch": "main"}
        if path.endswith("/commits/main"):
            sha = PATCHED_COMMIT if self.stale and path.startswith("/repos/example/orders/") else COMMIT
            return 200, {"sha": sha, "commit": {"tree": {"sha": TREE}}}
        if path.endswith(f"/git/trees/{TREE}?recursive=1"):
            return 200, {"truncated": False, "tree": [{"type": "blob", "mode": "100644", "path": FILE, "size": len(SOURCE)}]}
        if "/contents/" in path and path.endswith(f"?ref={COMMIT}"):
            value = SOURCE if FILE in path else "Expected behavior: show an empty list."
            return 200, {"type": "file", "encoding": "base64", "size": len(value), "content": base64.b64encode(value.encode()).decode()}
        if path.startswith("/slack-api/") and self.headers.get("Authorization") != "Bearer fake-slack-token":
            return 401, {}
        if path.startswith("/slack-api/conversations.history?"):
            return 200, {"ok": True, "messages": [
                {"text": "APP-123 reproduces for new users."},
                {"text": "APP-1234 is a different issue."},
            ]}
        if path == "/slack-api/conversations.open":
            return 200, {"ok": True, "channel": {"id": f"D{body['users']}"}}
        if path == "/slack-api/chat.postMessage":
            self.messages.append(body)
            return 200, {"ok": True}
        if path == "/v1/chat/completions":
            if self.headers.get("Authorization") != "Bearer fake-model-key":
                return 401, {}
            context = json.loads(body["messages"][1]["content"])
            self.model_calls.append(context)
            if "Propose a minimal fix" in body["messages"][0]["content"]:
                if self.move_base:
                    type(self).stale = True
                reply = {"repository": "example/orders", "summary": "Clear the loading flag.", "ready": True, "edits": [
                    {"path": FILE, "before": "not in the file" if self.bad_patch else "Loading => true", "after": "Loading => false"}
                ]}
            else:
                reply = {"cause": "The loading flag stays set.", "impact": "The spinner stays visible.",
                         "nextStep": "Correct the flag and add a test.", "citations": [
                             {"repository": "example/orders", "path": FILE, "line": 2},
                             {"repository": "example/orders", "path": FILE, "line": 900},
                             {"repository": "unknown/repo", "path": FILE, "line": 2},
                         ]}
            return 200, {"choices": [{"message": {"content": json.dumps(reply)}}]}
        if path in ("/repos/example/orders/git/trees", "/repos/example/orders/git/commits",
                    "/repos/example/orders/git/refs", "/repos/example/orders/pulls"):
            self.changes.append((path, body))
            return 201, {"html_url": "https://github.com/example/orders/pull/7"} if path.endswith("/pulls") else {"sha": PATCHED_COMMIT}
        return 404, {}


def http(url, body=None, headers=None):
    request = Request(url, data=body, headers=headers or {})
    try:
        with urlopen(request, timeout=4) as response:
            return response.status, json.load(response)
    except HTTPError as error:
        data = error.read()
        return error.code, json.loads(data) if data and error.headers.get_content_type() == "application/json" else None


def generate_env(upstream):
    return {
        "Saadi__ApiKey": API_KEY,
        "Saadi__Jira__BaseUrl": upstream,
        "Saadi__Jira__Email": "bot@example.com",
        "Saadi__Jira__Token": "fake-jira-token",
        "Saadi__GitHub__Token": "fake-github-token",
        "Saadi__GitHub__ApiBase": upstream,
        "Saadi__Model__Name": "fake-model",
        "Saadi__Model__ApiKey": "fake-model-key",
        "Saadi__Model__Endpoint": f"{upstream}/v1/chat/completions",
        "Saadi__Slack__TeamId": "T12345",
        "Saadi__Slack__SigningSecret": SIGNING_SECRET,
        "Saadi__Slack__BotToken": "fake-slack-token",
        "Saadi__Slack__ApiBase": f"{upstream}/slack-api",
        "Saadi__Projects__APP__Name": "Orders",
        "Saadi__Projects__APP__Repositories__0__Name": "example/orders",
        "Saadi__Projects__APP__Repositories__0__FocusPaths__0": FILE,
        "Saadi__Projects__APP__Wiki__Repository": "example/wiki",
        "Saadi__Projects__APP__Wiki__Path": "orders.md",
        "Saadi__Projects__APP__SlackChannels__0": "C12345",
        "Saadi__Projects__APP__SlackUserIds__0": "U12345",
        "Saadi__Projects__APP__SlackUserIds__1": "U56789",
        "Saadi__Projects__APP__SlackFixUserIds__0": "U56789",
        "Saadi__Projects__APP__AllowFix": "true",
    }


@contextmanager
def service(env):
    with socket.socket() as socket_for_port:
        socket_for_port.bind(("127.0.0.1", 0))
        port = socket_for_port.getsockname()[1]
    url = f"http://127.0.0.1:{port}"
    base_env = {k: v for k, v in os.environ.items() if not k.lower().startswith("saadi__")}
    with tempfile.TemporaryFile(mode="w+") as log:
        process = subprocess.Popen([os.environ.get("DOTNET", "dotnet"), str(DLL), "--urls", url],
                                   cwd=ROOT, env={**base_env, **env}, stdout=log, stderr=log)
        try:
            for _ in range(160):
                if process.poll() is not None:
                    raise RuntimeError("Saadi exited during startup.")
                try:
                    if http(f"{url}/health")[0] == 200:
                        break
                except URLError:
                    time.sleep(0.05)
            else:
                raise RuntimeError("Saadi did not start.")
            yield url
        except BaseException:
            log.seek(0)
            print(log.read(), flush=True)
            raise
        finally:
            process.terminate()
            process.wait(timeout=10)


def submit(service_url, action, ticket="APP-123", auth=AUTH):
    return http(f"{service_url}/api/jobs", json.dumps({"ticket": ticket, "action": action}).encode(),
                {"Content-Type": "application/json", **auth})


def wait_for_job(service_url, job, auth=AUTH):
    for _ in range(160):
        status, result = http(f"{service_url}/api/jobs/{job['id']}", headers=auth)
        assert status == 200
        if result["status"] in ("completed", "failed"):
            return result
        time.sleep(0.05)
    raise AssertionError("Job did not finish")


def slack_command(url, command, user="U12345", trigger="first", valid=True):
    body = urlencode({"team_id": "T12345", "user_id": user, "command": "/bug", "text": command, "trigger_id": trigger})
    timestamp = str(int(time.time()))
    signature = hmac.new(SIGNING_SECRET.encode(), f"v0:{timestamp}:{body}".encode(), hashlib.sha256).hexdigest()
    return http(f"{url}/slack/commands", body.encode(), {
        "Content-Type": "application/x-www-form-urlencoded",
        "X-Slack-Request-Timestamp": timestamp,
        "X-Slack-Signature": f"v0={signature}" if valid else "v0=invalid",
    })


def check_live(url):
    assert submit(url, "investigate", auth={})[0] == 401
    assert submit(url, "investigate", ticket="WRONG-123")[0] == 403
    assert submit(url, "investigate", ticket="../APP-123")[0] == 400
    code, job = submit(url, "investigate")
    assert code == 202
    result = wait_for_job(url, job)
    assert result["status"] == "completed", result
    report = result["investigation"]
    assert report["reproduced"] is False
    assert report["evidence"] == [
        f"http://127.0.0.1:{Upstream.origin_port}/browse/APP-123",
        f"https://github.com/example/orders/blob/{COMMIT}/{FILE}#L2",
    ], report
    context = Upstream.model_calls[-1]
    assert context["ticket"]["description"] == "No results"
    assert context["ticket"]["comments"] == ["Started after the last change"]
    assert context["slackNotes"] == ["APP-123 reproduces for new users."]
    assert context["wiki"]["content"] == "Expected behavior: show an empty list."
    assert Upstream.changes == []

    assert slack_command(url, "investigate APP-123", valid=False)[0] == 401
    assert "do not have access" in slack_command(url, "fix APP-123")[1]["text"]
    status_code, reply = slack_command(url, "investigate APP-123", trigger="approved")
    assert status_code == 200 and reply["response_type"] == "ephemeral"
    _, duplicate = slack_command(url, "investigate APP-123", trigger="approved")
    job_id = re.search(r"[0-9a-f]{32}", reply["text"])[0]
    assert job_id in duplicate["text"]
    assert slack_command(url, f"status {job_id}", user="U56789")[1]["text"] == "No matching job was found."
    for _ in range(160):
        if Upstream.messages:
            break
        time.sleep(0.05)
    assert len(Upstream.messages) == 1
    assert Upstream.messages[0]["channel"] == "DU12345"
    assert "The loading flag stays set." in Upstream.messages[0]["text"]

    Upstream.bad_patch = True
    _, job = submit(url, "fix")
    result = wait_for_job(url, job)
    assert result["status"] == "failed" and "unique location" in result["error"], result
    assert Upstream.changes == []
    Upstream.bad_patch = False

    Upstream.move_base = True
    _, job = submit(url, "fix")
    result = wait_for_job(url, job)
    assert result["status"] == "failed" and "base branch changed" in result["error"], result
    assert Upstream.changes == []
    Upstream.move_base = Upstream.stale = False

    _, job = submit(url, "fix")
    result = wait_for_job(url, job)
    assert result["fix"]["pullRequestUrl"] == "https://github.com/example/orders/pull/7", result
    tree, commit, ref, pull = [body for _, body in Upstream.changes]
    assert tree["base_tree"] == TREE
    assert tree["tree"][0]["content"] == SOURCE.replace("Loading => true", "Loading => false")
    assert commit["parents"] == [COMMIT]
    assert ref["ref"] == f"refs/heads/saadi/app-123-{job['id']}"
    assert pull["draft"] is True and pull["base"] == "main"
    assert pull["head"] == f"saadi/app-123-{job['id']}"


def main():
    with ThreadingHTTPServer(("127.0.0.1", 0), Upstream) as server:
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            Upstream.origin_port = server.server_port
            with service(generate_env(f"http://127.0.0.1:{server.server_port}")) as live:
                check_live(live)
        finally:
            server.shutdown()
            worker.join()
    with service({"Saadi__Demo": "true"}) as demo:
        _, job = submit(demo, "investigate", auth={})
        report = wait_for_job(demo, job, auth={})["investigation"]
        assert "empty-result" in report["summary"]
        _, job = submit(demo, "fix", auth={})
        fix = wait_for_job(demo, job, auth={})["fix"]
        assert fix["pullRequestUrl"] is None and "Demo verified" in fix["verification"]
    print("Passed live connector, Slack request, GitHub draft, rejected edit, stale base, and demo smoke checks.")


if __name__ == "__main__":
    main()
