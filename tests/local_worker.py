"""Exercise the Slack gateway and a real worker process against a private local folder."""

import json
from pathlib import Path
import os
import re
import subprocess
import sys
import tempfile
import threading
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


def worker(config):
    result = subprocess.run([sys.executable, str(ROOT / "tools/saadi_worker.py"), "--config", str(config), "--once"],
                            env={**os.environ, "SAADI_WORKER_TOKEN": TOKEN}, capture_output=True, text=True, timeout=20)
    assert result.returncode == 0, (result.stdout, result.stderr)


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
                "Saadi__Slack__BotToken": "fake-slack-token",
                "Saadi__Slack__ApiBase": f"http://127.0.0.1:{port}/slack-api",
                "Saadi__LocalProjects__ORDERS__WorkerToken": TOKEN,
                "Saadi__LocalProjects__ORDERS__SlackUserIds__0": "U12345",
                "Saadi__LocalProjects__ORDERS__SlackUserIds__1": "U56789",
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
        finally:
            mock.shutdown()
            thread.join()
    print("Passed Slack-only startup, permission checks, laptop worker, local patch, restart and lease tests.")


if __name__ == "__main__":
    main()
