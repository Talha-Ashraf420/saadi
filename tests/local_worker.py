"""Exercise the Slack gateway and a real worker process against a private local folder."""

import hashlib
import hmac
import json
from pathlib import Path
import os
import re
import subprocess
import sys
import tempfile
import threading
import time
from http.server import ThreadingHTTPServer

from smoke import Upstream, ROOT, service, http, slack_command, SIGNING_SECRET


TOKEN = "local-test-worker-token-does-not-grant-live-access"
SOURCE = "class Orders {\n  bool Loading => true;\n}\n"
PATH = "api/Orders.cs"


class WorkerUpstream(Upstream):
    messages = []
    model_inputs = []

    def answer(self, body):
        if self.path != "/local-model":
            return super().answer(body)
        context = json.loads(body["messages"][1]["content"])
        self.model_inputs.append(context)
        if "Decide what the user wants" in body["messages"][0]["content"]:
            assert "files" not in context
            message = context["message"].lower()
            if "hello" in message:
                result = {"intent": "reply", "summary": "Hi! How can I help with your work today?"}
            elif "false alarm" in message:
                assert context["recentFindingAvailable"]
                result = {"intent": "feedback", "verdict": "false-alarm", "reason": "The orders loading behavior is intended."}
            else:
                if "where exactly" in message:
                    assert any("orders" in turn["user"].lower() for turn in context["recentTurns"]), context
                result = {"intent": "project", "query": "orders loading flag"}
            return 200, {"choices": [{"message": {"content": json.dumps(result)}}]}
        result = {
            "summary": "The loading flag stays set after the orders request.",
            "evidence": [{"path": PATH, "line": 2}, {"path": "../outside.ts", "line": 5}, {"path": PATH, "line": 999}],
        }
        if "Propose a minimal patch" in body["messages"][0]["content"]:
            result["edits"] = [{"path": PATH, "before": "Loading => true", "after": "Loading => false"}]
        return 200, {"choices": [{"message": {"content": json.dumps(result)}}]}


def post_worker(url, route, body, token=TOKEN):
    return http(f"{url}/worker/{route}", json.dumps(body).encode(),
                {"Content-Type": "application/json", "Authorization": f"Bearer {token}"})


def submit_local(url, text, trigger, user="U12345"):
    code, reply = slack_command(url, text, trigger=trigger, user=user)
    assert code == 200
    found = re.search(r"[0-9a-f]{32}", reply["text"])
    return found[0] if found else None, reply["text"]


def slack_event(url, event=None, *, challenge=None, valid=True):
    payload = {"type": "url_verification", "challenge": challenge} if challenge is not None else {
        "type": "event_callback", "team_id": "T12345", "event": event
    }
    body = json.dumps(payload, ensure_ascii=False).encode()
    timestamp = str(int(time.time()))
    signature = hmac.new(SIGNING_SECRET.encode(), b"v0:" + timestamp.encode() + b":" + body, hashlib.sha256).hexdigest()
    return http(f"{url}/slack/events", body, {
        "Content-Type": "application/json",
        "X-Slack-Request-Timestamp": timestamp,
        "X-Slack-Signature": f"v0={signature}" if valid else "v0=invalid",
    })


def event(channel, ts, text, *, event_type="message", thread=None, user="U12345"):
    values = {"type": event_type, "channel": channel, "ts": ts, "text": text, "user": user,
              "channel_type": "im" if channel.startswith("D") else "channel"}
    if thread:
        values["thread_ts"] = thread
    return values


def worker(config):
    result = subprocess.run([sys.executable, str(ROOT / "tools/saadi_worker.py"), "--config", str(config), "--once"],
                            env={**os.environ, "SAADI_WORKER_TOKEN": TOKEN}, capture_output=True, text=True, timeout=20)
    assert result.returncode == 0, (result.stdout, result.stderr)


def check_chat(live, config, settings, base):
    assert slack_event(live, challenge="valid-challenge") == (200, {"challenge": "valid-challenge"})
    assert slack_event(live, challenge="invalid-challenge", valid=False)[0] == 401
    assert slack_event(live, event("COUTSIDE", "100.001", "<@U99999> hello", event_type="app_mention"))[0] == 200
    assert slack_event(live, event("CAPPROVED", "100.002", "hello from a channel bystander"))[0] == 200
    assert slack_event(live, event("DREQUESTER", "100.003", "hello", user="U34567"))[0] == 200
    assert slack_event(live, event("DREQUESTER", "100.004", "hello", user="U99999"))[0] == 200
    assert post_worker(live, "ORDERS/claim", {})[0] == 204
    incoming = event("DREQUESTER", "100.005", "Hello Saadi")
    assert slack_event(live, incoming)[0] == 200
    assert slack_event(live, incoming)[0] == 200
    worker(config)
    assert "Hi! How can I help" in WorkerUpstream.messages[-1]["text"]
    assert WorkerUpstream.messages[-1]["channel"] == "DREQUESTER"
    assert "thread_ts" not in WorkerUpstream.messages[-1]
    assert post_worker(live, "ORDERS/claim", {})[0] == 204

    first = event("CAPPROVED", "101.001", "<@U99999> Why do orders keep loading?", event_type="app_mention")
    follow_up = event("CAPPROVED", "101.002", "Where exactly?", thread="101.001")
    assert slack_event(live, first)[0] == 200
    assert slack_event(live, event("CAPPROVED", "101.001", "<@U99999> Why do orders keep loading?"))[0] == 200
    assert slack_event(live, follow_up)[0] == 200
    before = len(WorkerUpstream.messages)
    worker(config)
    worker(config)
    assert len(WorkerUpstream.messages) == before + 2
    assert WorkerUpstream.messages[-1]["thread_ts"] == "101.001"
    assert WorkerUpstream.messages[-1]["channel"] == "CAPPROVED"
    assert "api/Orders.cs:2" in WorkerUpstream.messages[-1]["text"]
    assert "Where exactly?" == WorkerUpstream.model_inputs[-1]["task"]
    assert "Why do orders keep loading?" == WorkerUpstream.model_inputs[-1]["recentTurns"][0]["user"]

    # Ordinary replies from people who have not started this conversation do not trigger Saadi.
    assert slack_event(live, event("CAPPROVED", "101.003", "Hi", thread="101.001", user="U56789"))[0] == 200
    assert post_worker(live, "ORDERS/claim", {})[0] == 204
    assert slack_event(live, event("CAPPROVED", "101.004",
        "That was a false alarm because the orders loading behavior is intended.", thread="101.001"))[0] == 200
    worker(config)
    assert "marked that finding as a false alarm" in WorkerUpstream.messages[-1]["text"]
    assert slack_event(live, event("CAPPROVED", "101.005", "Can you check the orders loading behavior again?", thread="101.001"))[0] == 200
    worker(config)
    assert any(note["verdict"] == "false-alarm" for note in WorkerUpstream.model_inputs[-1]["priorFeedback"])

    # Simulate the locally authenticated Codex CLI without using a real account or sending data.
    codex = base / "codex-stub"
    codex.write_text(f"#!{sys.executable}\n" + """import json, os, sys
assert '--sandbox' in sys.argv and 'read-only' in sys.argv
assert '--ignore-user-config' in sys.argv and 'shell_tool' in sys.argv
assert not any(key.startswith('SAADI_') for key in os.environ)
prompt = sys.stdin.read()
assert 'Hello from Slack' in prompt and 'class Orders' not in prompt
print(json.dumps({'intent':'reply','summary':'Hello from the Codex setup!'}))
""")
    codex.chmod(0o700)
    config.write_text(json.dumps({**settings, "serverUrl": live, "modelProvider": "codex", "codexExecutable": str(codex)}))
    assert slack_event(live, event("DREQUESTER", "102.001", "Hello from Slack"))[0] == 200
    worker(config)
    assert "Hello from the Codex setup!" in WorkerUpstream.messages[-1]["text"]


def main():
    with ThreadingHTTPServer(("127.0.0.1", 0), WorkerUpstream) as mock, tempfile.TemporaryDirectory() as folder:
        port = mock.server_port
        thread = threading.Thread(target=mock.serve_forever, daemon=True)
        thread.start()
        try:
            base = Path(folder)
            source = base / "cousin-project"
            (source / "api").mkdir(parents=True)
            (source / PATH).write_text(SOURCE)
            (source / "api" / "credentials.md").write_text("PRIVATE TEST SENTINEL")
            (base / "outside.ts").write_text("PRIVATE OUTSIDE SENTINEL")
            (source / "api" / "Linked.ts").symlink_to(base / "outside.ts")
            config = base / "worker.json"
            env = {
                "Saadi__JobStorePath": str(base / "jobs.json"),
                "Saadi__Slack__TeamId": "T12345",
                "Saadi__Slack__SigningSecret": SIGNING_SECRET,
                "Saadi__Slack__BotUserId": "U99999",
                "Saadi__Slack__BotToken": "fake-slack-token",
                "Saadi__Slack__ApiBase": f"http://127.0.0.1:{port}/slack-api",
                "Saadi__LocalProjects__ORDERS__WorkerToken": TOKEN,
                "Saadi__LocalProjects__ORDERS__SlackUserIds__0": "U12345",
                "Saadi__LocalProjects__ORDERS__SlackUserIds__1": "U56789",
                "Saadi__LocalProjects__ORDERS__SlackChannelIds__0": "CAPPROVED",
                "Saadi__LocalProjects__ORDERS__AllowPatches": "true",
            }
            settings = {
                "project": "ORDERS", "projectRoot": str(source), "focusPaths": [PATH, "api/Linked.ts"],
                "modelEndpoint": f"http://127.0.0.1:{port}/local-model", "model": "test",
                "allowPatches": True, "patchDirectory": str(base / "review-patches"),
            }
            with service(env) as live:
                assert http(f"{live}/health")[1]["mode"] == "live"
                assert submit_local(live, "task ORDERS look at loading", "denied", user="U34567")[0] is None
                assert post_worker(live, "ORDERS/claim", {}, "wrong")[0] == 401
                assert post_worker(live, "OTHER/claim", {})[0] == 401
                job, message = submit_local(live, "task ORDERS why do orders keep loading", "investigate")
                assert job and "Waiting for the project worker" in message
                assert submit_local(live, "task ORDERS why do orders keep loading", "investigate")[0] == job
                assert "No matching job" in slack_command(live, f"status {job}", user="U56789")[1]["text"]

            # A task queued while the laptop is offline survives a service restart.
            with service(env) as live:
                config.write_text(json.dumps({**settings, "serverUrl": live}))
                worker(config)
                assert list(WorkerUpstream.model_inputs[0]["files"]) == [PATH], WorkerUpstream.model_inputs
                assert len(WorkerUpstream.messages) == 1
                message = WorkerUpstream.messages[0]["text"]
                assert "completed" in message and f"{PATH}:2" in message and "outside.ts" not in message
                assert WorkerUpstream.messages[0]["channel"] == "DU12345"
                assert "completed" in slack_command(live, f"status {job}")[1]["text"]
                assert post_worker(live, "ORDERS/claim", {})[0] == 204
                feedback_reason = "The regression test confirmed that orders keep loading."
                assert "Feedback saved" in slack_command(live, f"feedback {job} confirmed {feedback_reason}")[1]["text"]
                assert "No matching finding" in slack_command(live,
                    f"feedback {job} false-alarm The expected state is clearly documented.", user="U56789")[1]["text"]
                follow_up, _ = submit_local(live, "task ORDERS check the orders loading case again", "follow-up")
                assert follow_up
                worker(config)
                assert WorkerUpstream.model_inputs[-1]["priorFeedback"][0]["reason"] == feedback_reason

                draft, _ = submit_local(live, "local-fix ORDERS fix the loading flag", "fix")
                assert draft
                worker(config)
                patch = base / "review-patches" / f"{draft}.patch"
                assert patch.is_file() and "Loading => false" in patch.read_text()
                assert (source / PATH).read_text() == SOURCE
                subprocess.run(["git", "apply", "--check", str(patch)], cwd=source, check=True)
                assert draft + ".patch" in WorkerUpstream.messages[-1]["text"]

                leased, _ = submit_local(live, "task ORDERS verify lease handling", "lease")
                code, assignment = post_worker(live, "ORDERS/claim", {})
                assert code == 200 and assignment["id"] == leased
                assert post_worker(live, "ORDERS/claim", {})[0] == 204
                result = {"id": leased, "lease": "0" * 32, "summary": "A completed test result.", "evidence": []}
                assert post_worker(live, "ORDERS/complete", result)[0] == 409
                result["lease"] = assignment["lease"]
                prior = len(WorkerUpstream.messages)
                assert post_worker(live, "ORDERS/complete", result)[0] == 200
                assert post_worker(live, "ORDERS/complete", result)[0] == 200
                assert len(WorkerUpstream.messages) == prior + 1
                check_chat(live, config, settings, base)
        finally:
            mock.shutdown()
            thread.join()
    print("Passed Slack-only startup, permission checks, laptop worker, local patch, restart, lease, conversation, feedback and Codex adapter tests.")


if __name__ == "__main__":
    main()
