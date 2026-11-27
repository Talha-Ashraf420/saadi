# Connect a local project to Saadi and Slack

Slack sends requests to Saadi on Railway. A worker running on the project owner's laptop asks Railway for tasks over HTTPS. It reads only the folder selected in its settings and returns a result. The laptop needs internet access and can be on a different network. The project can stay in an ordinary folder.

## 1. Install the Slack app

A workspace member with app installation permission can open [Slack's app settings](https://api.slack.com/apps), choose **Create New App → From an app manifest**, and paste the [Saadi manifest](slack-app-manifest.yml). The manifest already points to the Saadi service on Railway. Install the app in the chosen workspace. If workspace approval is required, ask an admin to approve the installation.

Record the workspace ID, the member ID of the person who will send requests, the app signing secret, and its bot token. Slack shows the signing secret under **Basic Information** and the bot token under **OAuth & Permissions**. The member ID can be copied from the member's profile. Enter the signing secret and bot token directly in Railway's service variables.

## 2. Configure the hosted service

Create a separate pairing token for each project, for example with Python's secret generator:

```sh
python3 -c 'import secrets; print(secrets.token_urlsafe(32))'
```

In the service's **Variables** tab, add the following settings as one staged change. `ORDERS` is a short project key. Use the same key on the laptop.

| Variable | Value |
| --- | --- |
| `Saadi__Slack__TeamId` | Slack workspace ID |
| `Saadi__Slack__BotToken` | Saadi app bot token |
| `Saadi__Slack__SigningSecret` | Saadi app signing secret |
| `Saadi__LocalProjects__ORDERS__WorkerToken` | The pairing token |
| `Saadi__LocalProjects__ORDERS__SlackUserIds__0` | Slack member ID that can send tasks |
| `Saadi__LocalProjects__ORDERS__AllowPatches` | `false` for investigations, `true` to enable local patch proposals |
| `Saadi__JobStorePath` | `/app/data/jobs.json` |
| `RAILWAY_RUN_UID` | `0` so the entrypoint can initialize the volume and then run Saadi as the app user |
| `Saadi__Demo` | `false` once Slack and the worker are ready |

Attach a Railway volume at `/app/data` and keep the service at one replica so queued tasks and results persist. This setup can run with only Slack and the worker settings. The model settings for local tasks belong on the laptop.

## 3. Start the worker on the laptop

1. Download [the worker script](../tools/saadi_worker.py) and [the example settings](worker.settings.example.json). They can live in a small tools folder. Rename the settings copy to `saadi-worker.local.json`.
2. Set `projectRoot` to the specific folder that contains the code, and optionally set `focusPaths` to important files relative to that folder. Set the endpoint and name of an OpenAI-compatible model. For an on-device Ollama model, the example endpoint works when Ollama is running and the named model is installed. For an approved hosted model, set its full chat completions endpoint and put its bearer API key in `SAADI_MODEL_API_KEY`. An on-device model keeps the source sent to the model on the laptop. Task descriptions and compact reports travel through Railway and Slack.
3. Set `SAADI_WORKER_TOKEN` in the worker terminal to the same project pairing token from Railway. Start the script with Python 3.9 or later. On macOS or Linux:

   ```sh
   python3 saadi_worker.py --config saadi-worker.local.json
   ```

   On Windows PowerShell:

   ```powershell
   py -3 saadi_worker.py --config saadi-worker.local.json
   ```

   Use your terminal or password manager's environment variable support for the tokens. Keep the worker window open while Saadi should accept tasks.

## 4. Try one task

```text
/bug task ORDERS Find why the orders page stays loading when there are no results.
/bug status JOB_ID
```

Saadi acknowledges the job and sends its result to the requester by direct message. If the laptop is offline, the task waits for the worker. Queued tasks expire after 24 hours.

After checking the result, use `/bug feedback JOB_ID confirmed REASON` or `/bug feedback JOB_ID false-alarm REASON`. Saadi passes relevant feedback to the laptop on future investigations for that project.

When enabled in both Railway and the worker settings, `/bug local-fix ORDERS Describe the requested change` prepares a patch in the laptop's configured patch folder. Your teammate reviews and applies the patch locally and runs the project tests.

## Watch the service and update Saadi from your Mac

Open **Deployments** in the Railway Saadi service or stream the logs from the linked Saadi checkout:

```sh
railway logs --service saadi --environment production
```

The logs show the job ID and when a task was queued, claimed, and completed. The Slack requester sees the full report. To update the hosted code, test the Saadi changes from the existing repo, push them, and deploy the tested checkout with `railway up --service saadi --environment production`. For worker changes, update the script copy on the laptop too.
