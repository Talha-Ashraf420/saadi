"""Exercise the Slack gateway and a real worker process against a private local folder."""

from datetime import datetime, timedelta, timezone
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
HERMES_MODEL_PATH = "/hermes-model/chat/completions"


class WorkerUpstream(Upstream):
    messages = []
    model_inputs = []
    deliveries = []
    delivery_faults = []

    def route(self, body=None):
        if self.path in ("/slack-api/chat.postMessage", "/slack-api/chat.update"):
            self.deliveries.append((self.path, body, time.monotonic()))
            if self.delivery_faults:
                status, payload, retry_after = self.delivery_faults.pop(0)
                self.send_response(status)
                self.send_header("Content-Type", "application/json")
                if retry_after is not None:
                    self.send_header("Retry-After", str(retry_after))
                self.end_headers()
                self.wfile.write(json.dumps(payload).encode())
                return
        if self.path == HERMES_MODEL_PATH and body.get("stream"):
            status, payload = self.answer(body)
            assert status == 200
            choice = payload["choices"][0]["message"]
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.end_headers()
            for delta, finish in ((choice, None), ({}, "stop")):
                chunk = {"id": "chatcmpl-saadi-test", "object": "chat.completion.chunk", "created": 123,
                         "model": body["model"], "choices": [{"index": 0, "delta": delta, "finish_reason": finish}]}
                self.wfile.write(f"data: {json.dumps(chunk)}\n\n".encode())
            self.wfile.write(b"data: [DONE]\n\n")
            return
        super().route(body)

    def answer(self, body):
        if self.path == "/slack-api/chat.update":
            for index, message in enumerate(self.messages, 1):
                if body["ts"] == f"123.{index:06}" and body["channel"] == message["channel"]:
                    self.messages[index - 1] = {**message, **body}
                    return 200, {"ok": True, "ts": body["ts"]}
            return 200, {"ok": False, "error": "message_not_found"}
        if self.path not in ("/local-model", HERMES_MODEL_PATH):
            return super().answer(body)
        if self.path == HERMES_MODEL_PATH:
            assert body["model"] == "test" and not body.get("tools")
        context = json.loads(next(message["content"] for message in body["messages"] if message["role"] == "user"))
        self.model_inputs.append(context)
        if "Decide what the user wants" in body["messages"][0]["content"]:
            assert "files" not in context
            message = context["message"].lower()
            if "hello from hermes" in message:
                result = {"intent": "reply", "summary": "Hello from the Hermes runtime!"}
            elif "hello" in message:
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
        return 200, {"id": "chatcmpl-saadi-test", "object": "chat.completion", "created": 123, "model": body["model"],
                     "choices": [{"index": 0, "finish_reason": "stop",
                                  "message": {"role": "assistant", "content": json.dumps(result)}}]}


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


def worker(config, extra_env=None):
    result = subprocess.run([sys.executable, str(ROOT / "tools/saadi_worker.py"), "--config", str(config), "--once"],
                            env={**os.environ, "SAADI_WORKER_TOKEN": TOKEN, **(extra_env or {})},
                            capture_output=True, text=True, timeout=20)
    assert result.returncode == 0, (result.stdout, result.stderr)


def wait_for(check, timeout=10):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        result = check()
        if result:
            return result
        time.sleep(0.05)
    raise AssertionError("Expected delivery did not happen")


def messages_matching(text):
    return [message for message in WorkerUpstream.messages if text in message["text"]]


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
    greeting, = wait_for(lambda: messages_matching("Hi! How can I help"))
    assert greeting["channel"] == "DREQUESTER" and greeting["thread_ts"] == "100.005"
    assert greeting["reply_broadcast"] is False
    assert [body["text"] for _, body, _ in WorkerUpstream.deliveries
            if body.get("thread_ts") == "100.005"] == [greeting["text"]]
    assert post_worker(live, "ORDERS/claim", {})[0] == 204

    first = event("CAPPROVED", "101.001", "<@U99999> Why do orders keep loading?", event_type="app_mention")
    follow_up = event("CAPPROVED", "101.002", "<@U99999> Where exactly?", event_type="app_mention",
                      thread="101.001", user="U56789")
    assert slack_event(live, first)[0] == 200
    assert slack_event(live, event("CAPPROVED", "101.001", "<@U99999> Why do orders keep loading?"))[0] == 200
    assert slack_event(live, follow_up)[0] == 200
    worker(config)
    worker(config)
    def answers():
        matches = [message for message in messages_matching("api/Orders.cs:2") if message.get("thread_ts") == "101.001"]
        return matches if len(matches) == 2 else None
    assert all(message["channel"] == "CAPPROVED" for message in wait_for(answers))
    assert "Where exactly?" == WorkerUpstream.model_inputs[-1]["task"]
    earlier, = WorkerUpstream.model_inputs[-1]["recentTurns"]
    assert earlier["user"] == "Why do orders keep loading?" and earlier["speaker"] == "teammate"
    assert f"{PATH}:2" in earlier["assistant"]

    # Neither participant's remarks to teammates summon Saadi.
    assert slack_event(live, event("CAPPROVED", "101.003", "Hi", thread="101.001", user="U56789"))[0] == 200
    assert slack_event(live, event("CAPPROVED", "101.006", "Please send me the screenshot", thread="101.001"))[0] == 200
    assert post_worker(live, "ORDERS/claim", {})[0] == 204
    assert slack_event(live, event("CAPPROVED", "101.004",
        "<@U99999> That was a false alarm because the orders loading behavior is intended.",
        event_type="app_mention", thread="101.001"))[0] == 200
    worker(config)
    wait_for(lambda: messages_matching("marked that finding as a false alarm"))
    assert slack_event(live, event("CAPPROVED", "101.005", "<@U99999> Can you check the orders loading behavior again?",
                                   event_type="app_mention", thread="101.001"))[0] == 200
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
    wait_for(lambda: messages_matching("Hello from the Codex setup!"))


def check_hermes(live, config, settings, base, port):
    profile = base / "hermes-profile"
    profile.mkdir()
    profile.joinpath("config.yaml").write_text(
        f"model:\n  provider: custom\n  default: test\n  base_url: http://127.0.0.1:{port}/hermes-model\n")
    python = os.environ.get("SAADI_TEST_HERMES_PYTHON")
    if not python:
        hermes = base / "hermes-python-stub"
        hermes.write_text(f"#!{sys.executable}\n" + """import json, os, sys
from pathlib import Path
assert sys.argv[1] == '-I' and Path(sys.argv[2]).name == 'saadi_hermes.py'
assert Path(os.environ['HERMES_HOME']).name == 'hermes-profile'
assert not any(key.startswith('SAADI_') for key in os.environ)
assert not any(Path.cwd().iterdir())
data = json.load(sys.stdin)
assert 'Hello from Hermes' in data['input'] and 'class Orders' not in data['input']
print(json.dumps({'intent':'reply','summary':'Hello from the Hermes runtime!'}))
""")
        hermes.chmod(0o700)
        python = str(hermes)
    config.write_text(json.dumps({**settings, "serverUrl": live, "modelProvider": "hermes",
                                  "hermesPython": python, "hermesHome": str(profile)}))
    assert slack_event(live, event("DREQUESTER", "102.002", "Hello from Hermes"))[0] == 200
    worker(config)
    wait_for(lambda: messages_matching("Hello from the Hermes runtime!"))
    if os.environ.get("SAADI_TEST_HERMES_PYTHON"):
        assert slack_event(live, event("DREQUESTER", "102.003", "Why do orders keep loading?"))[0] == 200
        worker(config)
        wait_for(lambda: any(message["channel"] == "DREQUESTER" for message in messages_matching(f"{PATH}:2")))
        assert WorkerUpstream.model_inputs[-1]["files"] == {PATH: SOURCE}


def check_claude(live, config, settings, base):
    claude = base / "claude-stub"
    claude.write_text(f"#!{sys.executable}\n" + """import json, os, sys
from pathlib import Path
assert '--safe-mode' in sys.argv and '--no-session-persistence' in sys.argv
assert sys.argv[sys.argv.index('--tools') + 1] == ''
assert sys.argv[sys.argv.index('--disallowed-tools') + 1] == '*'
assert json.loads(sys.argv[sys.argv.index('--mcp-config') + 1]) == {'mcpServers': {}}
assert '--model' not in sys.argv
assert not any(key.startswith('SAADI_') or key == 'CLAUDE_CODE_OAUTH_TOKEN' for key in os.environ)
assert not any(Path.cwd().iterdir())
context = json.load(sys.stdin)
if 'message' in context:
    assert 'files' not in context
    if context['message'] == 'Hello from Claude':
        answer = {'intent': 'reply', 'summary': 'Hello from Claude Code!'}
    else:
        assert context['message'] == 'Why do orders keep loading?'
        answer = {'intent': 'project', 'query': 'orders loading flag'}
else:
    assert list(context['files']) == ['api/Orders.cs'] and 'class Orders' in context['files']['api/Orders.cs']
    answer = {'summary': 'Claude found the loading flag.', 'evidence': [{'path': 'api/Orders.cs', 'line': 2}]}
print(json.dumps({'type': 'result', 'is_error': False, 'result': json.dumps(answer)}))
""")
    claude.chmod(0o700)
    config.write_text(json.dumps({**settings, "serverUrl": live, "modelProvider": "claude-code",
                                  "claudeExecutable": str(claude), "model": ""}))
    extra_env = {"CLAUDE_CODE_OAUTH_TOKEN": "fake-token-must-stay-out-of-the-child"}
    assert slack_event(live, event("DREQUESTER", "103.001", "Hello from Claude"))[0] == 200
    worker(config, extra_env)
    wait_for(lambda: messages_matching("Hello from Claude Code!"))
    assert slack_event(live, event("DREQUESTER", "103.002", "Why do orders keep loading?"))[0] == 200
    worker(config, extra_env)
    reply, = wait_for(lambda: messages_matching("Claude found the loading flag."))
    assert reply["channel"] == "DREQUESTER" and f"{PATH}:2" in reply["text"]


def check_delivery(env):
    mock = WorkerUpstream
    channel, thread = "CAPPROVED", "110.001"
    summary = "The delayed answer arrived."
    logs = []
    env = {**env, "Logging__LogLevel__Default": "Information", "Saadi__Slack__ProgressDelaySeconds": "2",
           "Saadi__LocalProjects__OTHER__SlackUserIds__0": "U56789",
           "Saadi__LocalProjects__OTHER__WorkerToken": f"{TOKEN}-other"}
    with service(env, logs) as live:
        requested_at = time.monotonic()
        assert slack_event(live, event(channel, thread, "<@U99999> Could you explain?", event_type="app_mention"))[0] == 200
        wait_for(lambda: messages_matching("Waiting for your laptop"))
        assert mock.deliveries[-1][2] - requested_at >= 1.8
        status, job = post_worker(live, "ORDERS/claim", {})
        assert status == 200
        wait_for(lambda: messages_matching("I’m working on your request."))
        faults = [(503, {"ok": False}, None), (429, {"ok": False}, 5)]
        mock.delivery_faults.extend(faults)
        result = {"id": job["id"], "lease": job["lease"], "summary": summary, "evidence": [], "mode": "reply"}
        assert post_worker(live, "ORDERS/complete", result)[0] == 200
        assert post_worker(live, "ORDERS/complete", result)[0] == 200
        state_path = Path(env["Saadi__JobStorePath"] + ".local.json")
        def scheduled_twice():
            task = next(task for task in json.loads(state_path.read_text()) if task["id"] == result["id"])
            return task["publication"]["attempts"] == 2
        wait_for(scheduled_twice)
        assert not messages_matching(summary)
        limited_at = mock.deliveries[-1][2]

    with service({**env, "Saadi__Slack__ProgressDelaySeconds": "0"}, logs) as live:
        assert post_worker(live, "ORDERS/complete", result)[0] == 200
        replies = wait_for(lambda: messages_matching(summary))
        assert len(replies) == 1 and replies[0]["channel"] == channel and replies[0]["thread_ts"] == thread
        sends = [entry for entry in mock.deliveries if entry[1]["text"] == summary]
        assert len(sends) == 3 and all(path.endswith("chat.update") for path, _, _ in sends)
        assert sends[-1][2] - limited_at >= 4.8
        assert post_worker(live, "ORDERS/complete", result)[0] == 200
        # A Slack error that requires fixing permission must be recorded and must never retry.
        assert slack_event(live, event("DREQUESTER", "110.002", "Another question"))[0] == 200
        wait_for(lambda: any(message["channel"] == "DREQUESTER" for message in messages_matching("Waiting for your laptop")))
        status, job = post_worker(live, "ORDERS/claim", {})
        assert status == 200
        wait_for(lambda: any(message["channel"] == "DREQUESTER" for message in messages_matching("I’m working on your request.")))
        bad_result = {**result, "id": job["id"], "lease": job["lease"], "summary": "A reply Slack denied."}
        mock.delivery_faults.append((200, {"ok": False, "error": "missing_scope"}, None))
        assert post_worker(live, "ORDERS/complete", bad_result)[0] == 200
        def failed():
            task = next(task for task in json.loads(state_path.read_text()) if task["id"] == job["id"])
            return task["publication"].get("failed") == "result"
        wait_for(failed)
        assert sum(body["text"] == bad_result["summary"] for _, body, _ in mock.deliveries) == 1
        assert sum(body["text"] == summary for _, body, _ in mock.deliveries) == 3

        # If Slack was unavailable for the first status, the final answer can create the message.
        mock.delivery_faults.append((503, {"ok": False}, None))
        assert slack_event(live, event("DREQUESTER", "110.003", "A question during an outage"))[0] == 200
        def waiting_to_retry():
            return any(task["trigger"] == "message:DREQUESTER:110.003" and
                       task["publication"].get("attemptedStage") == "waiting"
                       for task in json.loads(state_path.read_text()))
        wait_for(waiting_to_retry)
        status, job = post_worker(live, "ORDERS/claim", {})
        assert status == 200
        after_outage = {**result, "id": job["id"], "lease": job["lease"], "summary": "Slack recovered."}
        assert post_worker(live, "ORDERS/complete", after_outage)[0] == 200
        reply, = wait_for(lambda: messages_matching(after_outage["summary"]))
        assert reply["channel"] == "DREQUESTER" and reply["thread_ts"] == "110.003"
        assert [path for path, body, _ in mock.deliveries if body["text"] == after_outage["summary"]] == [
            "/slack-api/chat.postMessage"]
        ambiguous = event("DSECOND", "110.004", "Can you look at this project?", user="U56789")
        assert slack_event(live, ambiguous)[0] == 200
        assert slack_event(live, ambiguous)[0] == 200
        clarification, = wait_for(lambda: messages_matching("Which project should I look at?"))
        assert clarification["channel"] == "DSECOND" and clarification["thread_ts"] == "110.004"
        assert post_worker(live, "ORDERS/claim", {})[0] == 204

    trace = "\n".join(logs)
    for entry in ("Slack result queued", "Slack delivery retry scheduled", "Reason=http_503", "Reason=http_429",
                  "Slack delivery sent", "Stage=waiting", "Stage=working", "Stage=result",
                  "Slack delivery failed", "Reason=missing_scope"):
        assert entry in trace, entry
    assert summary not in trace and bad_result["summary"] not in trace


def check_thread_memory(env, base):
    jobs = str(base / "old-thread-jobs.json")
    state_path = Path(jobs + ".local.json")
    other_token = f"{TOKEN}-other"
    env = {**env, "Saadi__JobStorePath": jobs,
           "Saadi__LocalProjects__OTHER__WorkerToken": other_token,
           "Saadi__LocalProjects__OTHER__SlackUserIds__0": "U34567",
           "Saadi__LocalProjects__OTHER__SlackUserIds__1": "U56789",
           "Saadi__LocalProjects__OTHER__SlackChannelIds__0": "CAPPROVED"}
    now = datetime.now(timezone.utc)

    def seed(number, days, **details):
        return {"id": f"{number:032x}", "project": "ORDERS", "user": "U12345", "action": "task",
                "trigger": f"seed-{number}", "prompt": "", "created": (now - timedelta(days=days)).isoformat(),
                "summary": "Unrelated archived work.", "state": "completed", **details}

    room = {"key": "T12345:CAPPROVED:U12345:210.001", "channel": "CAPPROVED", "thread": "210.001"}
    legacy_dm = {"key": "T12345:DLEGACY:U12345:dm", "channel": "DLEGACY", "thread": None}
    old_question = "Why did we keep the checkout loading guard?"
    state = [
        seed(1, 70, action="chat", topic=old_question, conversation=room,
             summary="We kept the checkout guard while investigating the empty response.",
             evidence=[{"path": PATH, "line": 2}]),
        seed(2, 65, action="chat", topic="Private topic for the original author.", conversation=legacy_dm,
             trigger="message:DLEGACY:211.001", publication={"published": "result", "timestamp": "211.002"}),
        *[seed(i, 30 + i, action="chat", topic=f"Later thread update {i}", conversation=room)
          for i in range(3, 11)],
        *[seed(i, 2) for i in range(11, 257)]
    ]
    state_path.write_text(json.dumps(state))

    def claim(live):
        status, job = post_worker(live, "ORDERS/claim", {})
        assert status == 200, job
        return job

    def complete(live, job, summary):
        assert post_worker(live, "ORDERS/complete", {
            "id": job["id"], "lease": job["lease"], "summary": summary, "evidence": [], "mode": "reply"
        })[0] == 200

    with service(env) as live:
        # Submitting a new root message evicts the oldest completed task into thread memory.
        assert slack_event(live, event("DLEGACY", "211.003", "Start a fresh private topic"))[0] == 200
        job = claim(live)
        assert job["conversationHistory"] == []
        complete(live, job, "A fresh private reply.")
        reply, = wait_for(lambda: messages_matching("A fresh private reply."))
        assert reply["thread_ts"] == "211.003"
        assert all(task["id"] != state[0]["id"] for task in json.loads(state_path.read_text()))

    with service(env) as live:
        # Access to another project in the same channel is insufficient for this thread.
        assert slack_event(live, event("CAPPROVED", "210.100", "<@U99999> Which file?",
                                       event_type="app_mention", thread="210.001", user="U34567"))[0] == 200
        assert post_worker(live, "ORDERS/claim", {})[0] == 204
        assert post_worker(live, "OTHER/claim", {}, other_token)[0] == 204

        assert slack_event(live, event("CAPPROVED", "210.101", "<@U99999> Which file did you mean?",
                                       event_type="app_mention", thread="210.001", user="U56789"))[0] == 200
        job = claim(live)
        remembered = job["conversationHistory"]
        assert remembered[0]["user"] == old_question and remembered[0]["speaker"] == "teammate"
        assert f"{PATH}:2" in remembered[0]["assistant"]
        assert len(remembered) > 5 and all("Private topic" not in turn["user"] for turn in remembered)
        assert job["canGiveFeedback"] is False
        complete(live, job, "The teammate recovered the checkout file.")
        reply, = wait_for(lambda: messages_matching("The teammate recovered the checkout file."))
        assert reply["thread_ts"] == "210.001"

        # An archived legacy DM can still be continued under its original bot reply.
        assert slack_event(live, event("DLEGACY", "211.004", "What did you say earlier?", thread="211.002"))[0] == 200
        job = claim(live)
        earlier, = job["conversationHistory"]
        assert earlier["user"] == state[1]["topic"] and earlier["speaker"] == "you"
        complete(live, job, "A reply in a legacy DM thread.")
        reply, = wait_for(lambda: messages_matching("A reply in a legacy DM thread."))
        assert reply["thread_ts"] == "211.002"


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
                wait_for(lambda: messages_matching(job))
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
                wait_for(lambda: messages_matching(draft + ".patch"))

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
                wait_for(lambda: messages_matching("A completed test result."))
                assert len(WorkerUpstream.messages) == prior + 1
                check_chat(live, config, settings, base)
                check_hermes(live, config, settings, base, port)
                check_claude(live, config, settings, base)
            check_delivery(env)
            check_thread_memory(env, base)
        finally:
            mock.shutdown()
            thread.join()
    print("Passed Slack startup, permissions, laptop worker, patches, leases, quiet threads, persistent history, feedback, model adapters, and durable delivery tests.")


if __name__ == "__main__":
    main()
