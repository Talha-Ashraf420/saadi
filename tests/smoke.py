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
WEBHOOK_SECRET = "local-smoke-github-webhook-secret"
AUTH = {"Authorization": f"Bearer {API_KEY}"}
COMMIT = "1" * 40
TREE = "2" * 40
PATCHED_COMMIT = "3" * 40
FILE = "src/Orders.cs"
SOURCE = "class Orders {\n  bool Loading => true;\n}\n"
BUG_REASON = "The regression test confirms the loading flag stays set."
FALSE_ALARM_REASON = "Existing orders are deliberately hidden until the filter is applied."


class Upstream(BaseHTTPRequestHandler):
    requests = []
    changes = []
    messages = []
    model_calls = []
    bad_patch = False
    move_base = False
    stale = False
    check_state = "pending"
    comments = []
    review_head = COMMIT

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
        if re.match(r"/rest/api/3/issue/(APP-(123|124|999)|OTHER-123)\?", path):
            if self.headers.get("Authorization") != "Basic " + base64.b64encode(b"bot@example.com:fake-jira-token").decode():
                return 401, {}
            return 200, {"fields": {
                "summary": "Customer changed billing address" if "APP-999" in path else "Orders never finish loading",
                "description": {"type": "doc", "content": [{"type": "paragraph", "content": [{"type": "text", "text": "No results"}]}]},
                "comment": {"comments": [{"body": "Started after the last change"}]},
            }}
        if path.startswith("/repos/") and self.headers.get("Authorization") != "Bearer fake-github-token":
            return 401, {}
        if path in ("/repos/example/orders", "/repos/example/wiki", "/repos/example/other"):
            return 200, {"default_branch": "main", "private": True}
        if path.startswith(f"/repos/example/orders/commits/{PATCHED_COMMIT}/check-runs?"):
            checks = [{"id": 500, "name": "Build and test", "head_sha": PATCHED_COMMIT, "status": "completed",
                       "conclusion": "success", "app": {"slug": "unexpected-check-app"}}]
            if self.check_state != "pending":
                checks.append({"id": 600, "name": "Build and test", "head_sha": PATCHED_COMMIT, "status": "completed",
                               "conclusion": self.check_state, "app": {"slug": "github-actions"},
                               "html_url": "https://github.com/example/orders/actions/runs/110"})
            return 200, {"check_runs": checks}
        if self.command == "GET" and re.fullmatch(r"/repos/example/orders/pulls/(7|42|43|44|45)", path):
            number = int(path.split("/")[-1])
            return 200, {
                "number": number, "title": "Render the orders list", "changed_files": 1,
                "head": {"sha": PATCHED_COMMIT if number == 7 else self.review_head, "ref": "feature",
                         "repo": {"full_name": "example/orders"}},
                "base": {"ref": "main"}, "state": "closed" if number == 43 else "open", "merged": number == 43,
                "html_url": f"https://github.com/example/orders/pull/{number}",
            }
        if re.fullmatch(r"/repos/example/orders/pulls/(42|43|44|45)/files\?per_page=50", path):
            return 200, [{"filename": FILE, "patch": "@@ -1,3 +1,4 @@\n class Orders {\n+  bool HasRows => false;\n+  bool IsLoading => false;\n-  bool Loading => true;\n }"}]
        if self.command == "POST" and re.fullmatch(r"/repos/example/orders/issues/(42|44|45)/comments", path):
            self.comments.append(body["body"])
            return 201, {"id": 12}
        if path.endswith(("/commits/main", "/commits/feature")):
            sha = PATCHED_COMMIT if self.stale and path.startswith("/repos/example/orders/") else COMMIT
            return 200, {"sha": sha, "commit": {"tree": {"sha": TREE}}}
        if path.endswith(f"/git/trees/{TREE}?recursive=1"):
            file = "orders.md" if path.startswith("/repos/example/wiki/") else FILE
            return 200, {"truncated": False, "tree": [{"type": "blob", "mode": "100644", "path": file, "size": len(SOURCE)}]}
        if "/contents/" in path and path.endswith(f"?ref={COMMIT}"):
            value = SOURCE if FILE in path else "Expected behavior: show an empty list."
            return 200, {"type": "file", "encoding": "base64", "size": len(value), "content": base64.b64encode(value.encode()).decode()}
        if path.startswith("/slack-api/") and self.headers.get("Authorization") != "Bearer fake-slack-token":
            return 401, {}
        if path.startswith("/slack-api/conversations.history?"):
            return 200, {"ok": True, "messages": [
                {"text": "APP-123 reproduces for new users.", "ts": "111.000222", "reply_count": 1},
                {"text": "APP-1234 is a different issue."},
            ]}
        if path.startswith("/slack-api/conversations.replies?"):
            return 200, {"ok": True, "messages": [
                {"text": "APP-123 reproduces for new users."},
                {"text": "It happens when the API returns no orders."},
            ]}
        if path == "/slack-api/conversations.open":
            return 200, {"ok": True, "channel": {"id": f"D{body['users']}"}}
        if path == "/slack-api/chat.postMessage":
            self.messages.append(body)
            return 200, {"ok": True, "ts": f"123.{len(self.messages):06}"}
        if path == "/v1/chat/completions":
            if self.headers.get("Authorization") != "Bearer fake-model-key":
                return 401, {}
            context = json.loads(body["messages"][1]["content"])
            self.model_calls.append(context)
            prompt = body["messages"][0]["content"]
            if "Act as an independent reviewer" in prompt:
                assert [(item["path"], item["line"]) for item in context["findings"]] == [(FILE, 2), (FILE, 3)]
                previously_dismissed = any(lesson["verdict"] == "false-alarm" and lesson["reason"] == FALSE_ALARM_REASON
                                           for lesson in context["priorFeedback"])
                reply = {"confirmed": [] if previously_dismissed else [0]}
            elif "Review the changed Angular" in prompt:
                assert "priorFeedback" not in context
                reply = {"findings": [
                    {"path": FILE, "line": 2, "problem": "Existing orders are always hidden.", "impact": "Orders are not rendered.", "test": "Load an account with an order."},
                    {"path": FILE, "line": 3, "problem": "Uncertain claim.", "impact": "Uncertain impact.", "test": "Try it."},
                    {"path": FILE, "line": 900, "problem": "Outside the diff.", "impact": "Unknown.", "test": "Try it."},
                ]}
            elif "Draft one Markdown page" in prompt:
                reply = {"changed": True, "summary": "Document the Orders empty state.",
                         "markdown": "# Orders wiki\n\nThe Orders page renders an empty list when there are no orders."}
            elif "Propose a minimal fix" in prompt:
                if self.move_base:
                    type(self).stale = True
                reply = {"repository": "example/orders", "summary": "Clear the loading flag.", "ready": True, "edits": [
                    {"path": FILE, "before": "not in the file" if self.bad_patch else "Loading => true", "after": "Loading => false"}
                ]}
            else:
                recalled = any(lesson["verdict"] == "confirmed" and lesson["reason"] == BUG_REASON
                               for lesson in context["priorFeedback"])
                reply = {"cause": "Check the previously confirmed loading flag again." if recalled else "The loading flag stays set.",
                         "impact": "The spinner stays visible.",
                         "nextStep": "Correct the flag and add a test.", "citations": [
                             {"repository": "example/orders", "path": FILE, "line": 2},
                             {"repository": "example/orders", "path": FILE, "line": 900},
                             {"repository": "unknown/repo", "path": FILE, "line": 2},
                         ]}
            return 200, {"choices": [{"message": {"content": json.dumps(reply)}}]}
        if self.command == "POST" and re.fullmatch(r"/repos/example/(orders|wiki)/(git/(trees|commits|refs)|pulls)", path):
            self.changes.append((path, body))
            wiki = path.startswith("/repos/example/wiki/")
            if path.endswith("/pulls"):
                repo, number = ("wiki", 9) if wiki else ("orders", 7)
                return 201, {"number": number, "html_url": f"https://github.com/example/{repo}/pull/{number}"}
            return 201, {"sha": PATCHED_COMMIT}
        return 404, {}


def http(url, body=None, headers=None, method=None):
    request = Request(url, data=body, headers=headers or {}, method=method)
    try:
        with urlopen(request, timeout=4) as response:
            raw = response.read()
            return response.status, json.loads(raw) if raw else None
    except HTTPError as error:
        data = error.read()
        return error.code, json.loads(data) if data and error.headers.get_content_type() == "application/json" else None


def generate_env(upstream, store):
    return {
        "Saadi__ApiKey": API_KEY,
        "Saadi__JobStorePath": str(store),
        "Saadi__CheckPollSeconds": "1",
        "Saadi__Jira__BaseUrl": upstream,
        "Saadi__Jira__Email": "bot@example.com",
        "Saadi__Jira__Token": "fake-jira-token",
        "Saadi__GitHub__Token": "fake-github-token",
        "Saadi__GitHub__ApiBase": upstream,
        "Saadi__GitHub__WebhookSecret": WEBHOOK_SECRET,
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
        "Saadi__Projects__APP__Repositories__0__RequiredChecks__0": "Build and test",
        "Saadi__Projects__APP__Wiki__Repository": "example/wiki",
        "Saadi__Projects__APP__Wiki__Path": "orders.md",
        "Saadi__Projects__APP__SlackChannels__0": "C12345",
        "Saadi__Projects__APP__SlackUserIds__0": "U12345",
        "Saadi__Projects__APP__SlackUserIds__1": "U56789",
        "Saadi__Projects__APP__SlackFixUserIds__0": "U56789",
        "Saadi__Projects__APP__SlackFeedbackUserIds__0": "U34567",
        "Saadi__Projects__OTHER__Name": "Other project",
        "Saadi__Projects__OTHER__Repositories__0__Name": "example/other",
        "Saadi__Projects__APP__AllowFix": "true",
        "Saadi__Projects__APP__ReviewPullRequests": "true",
        "Saadi__Projects__APP__AllowWikiDrafts": "true",
        "Saadi__Projects__APP__WikiOnMerge": "true",
    }


@contextmanager
def service(env, logs=None):
    with socket.socket() as socket_for_port:
        socket_for_port.bind(("127.0.0.1", 0))
        port = socket_for_port.getsockname()[1]
    url = f"http://127.0.0.1:{port}"
    base_env = {k: v for k, v in os.environ.items() if not k.lower().startswith("saadi__")}
    with tempfile.TemporaryFile(mode="w+") as log:
        process = subprocess.Popen([os.environ.get("DOTNET", "dotnet"), str(DLL), "--urls", url],
                                   cwd=ROOT, env={**base_env, "Logging__LogLevel__Default": "Warning", **env}, stdout=log, stderr=log)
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
            if logs is not None:
                log.seek(0)
                logs.append(log.read())


def submit(service_url, action, ticket="APP-123", auth=AUTH):
    return http(f"{service_url}/api/jobs", json.dumps({"ticket": ticket, "action": action}).encode(),
                {"Content-Type": "application/json", **auth})


def wait_for_job(service_url, job, auth=AUTH, statuses=("completed", "failed", "interrupted")):
    for _ in range(160):
        status, result = http(f"{service_url}/api/jobs/{job['id']}", headers=auth)
        assert status == 200
        if result["status"] in statuses:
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
    assert context["slackNotes"] == ["APP-123 reproduces for new users.", "It happens when the API returns no orders."]
    assert context["wiki"]["content"] == "Expected behavior: show an empty list."
    assert context["priorFeedback"] == []
    original_job = job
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
    result = wait_for_job(url, job, statuses=("checking", "failed"))
    assert result["status"] == "checking", result
    assert result["fix"]["pullRequestUrl"] == "https://github.com/example/orders/pull/7", result
    tree, commit, ref, pull = [body for _, body in Upstream.changes]
    assert tree["base_tree"] == TREE
    assert tree["tree"][0]["content"] == SOURCE.replace("Loading => true", "Loading => false")
    assert commit["parents"] == [COMMIT]
    assert ref["ref"] == f"refs/heads/saadi/app-123-{job['id']}"
    assert pull["draft"] is True and pull["base"] == "main"
    assert pull["head"] == f"saadi/app-123-{job['id']}"
    return job, original_job, job_id


def webhook(url, action="opened", head=COMMIT, number=42, merged=False, signed=True):
    payload = json.dumps({
        "action": action, "number": number,
        "repository": {"full_name": "example/orders", "default_branch": "main"},
        "pull_request": {"head": {"ref": "feature", "sha": head}, "base": {"ref": "main"}, "draft": False, "merged": merged},
    }).encode()
    signature = hmac.new(WEBHOOK_SECRET.encode(), payload, hashlib.sha256).hexdigest()
    return http(f"{url}/github/webhook", payload, {
        "Content-Type": "application/json",
        "X-GitHub-Event": "pull_request",
        "X-Hub-Signature-256": f"sha256={signature}" if signed else "sha256=invalid",
    })


def check_automation(url):
    assert webhook(url, signed=False)[0] == 401
    status, job = webhook(url)
    assert status == 202
    assert webhook(url)[1]["id"] == job["id"]
    review = wait_for_job(url, job)["review"]
    assert review["published"] and len(review["findings"]) == 1, review
    assert review["findings"][0]["url"] == f"https://github.com/example/orders/blob/{COMMIT}/{FILE}#L2"
    assert len(Upstream.comments) == 1 and "Existing orders are always hidden" in Upstream.comments[0]
    assert "Uncertain claim" not in Upstream.comments[0]
    finding_ref = f"{job['id']}:1"
    assert f"/bug fix-review {finding_ref}" in Upstream.comments[0]
    assert "do not have access" in slack_command(url, f"fix-review {finding_ref}")[1]["text"]
    assert submit(url, "fix-review", ticket=f"{job['id']}:5")[0] == 404
    before_fix = len(Upstream.changes)
    fix_status, follow_up = submit(url, "fix-review", ticket=finding_ref)
    assert fix_status == 202
    fix = wait_for_job(url, follow_up, statuses=("checking", "failed"))
    assert fix["status"] == "checking", fix
    assert Upstream.changes[before_fix + 3][1]["base"] == "feature"

    stale_status, stale_job = webhook(url, "synchronize", head="9" * 40)
    assert stale_status == 202
    stale_review = wait_for_job(url, stale_job)["review"]
    assert stale_review["published"] is False and len(Upstream.comments) == 1

    before_wiki = len(Upstream.changes)
    wiki_status, wiki_job = webhook(url, "closed", number=43, merged=True)
    assert wiki_status == 202
    wiki = wait_for_job(url, wiki_job)["wiki"]
    assert wiki["pullRequestUrl"] == "https://github.com/example/wiki/pull/9", wiki
    wiki_tree = Upstream.changes[before_wiki][1]["tree"][0]
    assert wiki_tree["path"] == "orders.md" and "# Orders wiki" in wiki_tree["content"]
    assert "https://github.com/example/orders/pull/43" in wiki_tree["content"]
    assert "do not have access" in slack_command(url, "wiki APP")[1]["text"]
    return finding_ref


def feedback(url, reference, verdict=None, reason=None, auth=AUTH):
    data = None if verdict is None else json.dumps({"verdict": verdict, "reason": reason}).encode()
    return http(f"{url}/api/feedback/{reference}", data,
                {**auth, **({"Content-Type": "application/json"} if data else {})}, "PUT" if data else "GET")


def check_feedback(url, investigation_id, slack_investigation_id, finding_ref):
    assert feedback(url, investigation_id, "confirmed", BUG_REASON, auth={})[0] == 401
    assert feedback(url, investigation_id, "maybe", BUG_REASON)[0] == 400
    assert feedback(url, investigation_id, "confirmed", "yes")[0] == 400
    assert feedback(url, "a" * 32, "confirmed", BUG_REASON)[0] == 404
    assert feedback(url, slack_investigation_id, "confirmed", BUG_REASON)[0] == 404
    assert feedback(url, investigation_id)[1]["verdict"] == "unrated"
    status, saved = feedback(url, investigation_id, "confirmed", BUG_REASON)
    assert status == 200 and saved["verdict"] == "confirmed"
    assert feedback(url, investigation_id, "confirmed", BUG_REASON)[1]["reviewers"] == 1

    for ticket, should_recall in [("APP-123", True), ("APP-124", True), ("APP-999", False), ("OTHER-123", False)]:
        status, job = submit(url, "investigate", ticket=ticket)
        assert status == 202
        result = wait_for_job(url, job)
        assert result["status"] == "completed", result
        assert ("previously confirmed" in result["investigation"]["summary"]) == should_recall, result
        lessons = Upstream.model_calls[-1]["priorFeedback"]
        assert [lesson["verdict"] for lesson in lessons] == (["confirmed"] if should_recall else []), lessons

    verdict_command = f"feedback {finding_ref} false-alarm {FALSE_ALARM_REASON}"
    assert "No matching finding" in slack_command(url, verdict_command)[1]["text"]
    assert "No matching finding" in slack_command(url, f"feedback {slack_investigation_id} confirmed {BUG_REASON}", user="U34567")[1]["text"]
    assert "false-alarm (1 reviewer" in slack_command(url, verdict_command, user="U56789")[1]["text"]
    opposite = f"feedback {finding_ref} confirmed A test shows existing orders are hidden incorrectly."
    assert "conflicted (2 reviewer" in slack_command(url, opposite, user="U34567")[1]["text"]

    status, conflicted_job = webhook(url, number=45)
    assert status == 202
    assert wait_for_job(url, conflicted_job)["review"]["published"]
    assert Upstream.model_calls[-1]["priorFeedback"] == []

    assert "false-alarm (2 reviewer" in slack_command(url, verdict_command, user="U34567")[1]["text"]
    status, new_job = webhook(url, number=44)
    assert status == 202
    review = wait_for_job(url, new_job)["review"]
    assert review["published"] is False and review["findings"] == [], review
    assert [lesson["reason"] for lesson in Upstream.model_calls[-1]["priorFeedback"]] == [FALSE_ALARM_REASON]
    assert len(Upstream.comments) == 2
    assert all(FALSE_ALARM_REASON not in comment for comment in Upstream.comments)


def main():
    with ThreadingHTTPServer(("127.0.0.1", 0), Upstream) as server:
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            Upstream.origin_port = server.server_port
            with tempfile.TemporaryDirectory() as temp:
                jobs_file = Path(temp) / "jobs.json"
                env = generate_env(f"http://127.0.0.1:{server.server_port}", jobs_file)
                with service(env) as live:
                    draft_job, investigation, slack_investigation_id = check_live(live)
                    finding_ref = check_automation(live)
                    check_feedback(live, investigation["id"], slack_investigation_id, finding_ref)
                    pending = wait_for_job(live, draft_job, statuses=("checking",))
                    assert pending["fix"]["checkResult"]["state"] == "pending"
                # The feedback should still work after the original job has aged out.
                entries = json.loads(jobs_file.read_text())
                jobs_file.write_text(json.dumps([entry for entry in entries if entry["request"]["id"] != investigation["id"]]))
                Upstream.check_state = "success"
                with service(env) as restarted:
                    verified = wait_for_job(restarted, draft_job)
                    checks = verified["fix"]["checkResult"]
                    assert checks["state"] == "passed" and checks["checks"][0]["state"] == "success", verified
                    assert verified["fix"]["draft"]["head"] == PATCHED_COMMIT
                    assert webhook(restarted)[0] == 202
                    assert len(Upstream.comments) == 2
                    assert feedback(restarted, investigation["id"])[1]["verdict"] == "confirmed"
                    assert feedback(restarted, finding_ref)[1]["reviewers"] == 2
                    _, new_investigation = submit(restarted, "investigate")
                    assert "previously confirmed" in wait_for_job(restarted, new_investigation)["investigation"]["summary"]
                    Upstream.check_state = "skipped"
                    _, skipped_job = submit(restarted, "fix")
                    skipped = wait_for_job(restarted, skipped_job)["fix"]["checkResult"]
                    assert skipped["state"] == "unverified" and skipped["checks"][0]["state"] == "skipped", skipped
                    Upstream.check_state = "failure"
                    _, failed_job = submit(restarted, "fix")
                    failed = wait_for_job(restarted, failed_job)["fix"]["checkResult"]
                    assert failed["state"] == "failed", failed
        finally:
            server.shutdown()
            worker.join()
    with service({"Saadi__Demo": "true"}) as demo:
        _, job = submit(demo, "investigate", auth={})
        report = wait_for_job(demo, job, auth={})["investigation"]
        assert "empty-result" in report["summary"]
        assert feedback(demo, job["id"], "confirmed", BUG_REASON, auth={})[1]["verdict"] == "confirmed"
        _, job = submit(demo, "fix", auth={})
        fix = wait_for_job(demo, job, auth={})["fix"]
        assert fix["pullRequestUrl"] is None and "Demo verified" in fix["verification"]
    print("Passed live connectors, Slack threads, fix publishing and CI, restart recovery, PR reviews, wiki drafts, persistent feedback and project isolation, and demo smoke checks.")


if __name__ == "__main__":
    main()
