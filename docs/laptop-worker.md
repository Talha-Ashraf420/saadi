# Talk to Saadi in Slack

Message Saadi just as you would message a teammate. In a direct message, write normally. In an approved channel, tag **@Saadi** once, then reply in the same thread. The laptop worker uses the recent conversation to understand follow-ups such as “Where exactly?” or “Can you explain that more simply?”

Try a few ordinary messages:

> Hi Saadi, help me plan what to work on today.

> @Saadi, can you look at why the orders page keeps loading?

> Where is that handled in the backend?

> That turned out to be a false alarm because the page intentionally waits for filters.

Saadi on Railway receives the message. A worker running on the project owner's laptop picks it up over HTTPS. By default in the example setup, the worker runs Hermes Agent to decide whether to reply directly or look at the selected folder. It can also prepare a local patch when asked and enabled. The patch stays on the laptop for the owner to review and apply. She can use an ordinary project folder.

## One-time setup

### Slack and Railway

1. A workspace member with app installation permission opens [Slack's app settings](https://api.slack.com/apps) and creates an app from the [Saadi manifest](slack-app-manifest.yml). Install it in the intended workspace. For an existing Saadi app, update its manifest and reinstall it to grant the new scopes.
2. Pair the project. Generate a separate random token per project, for example with `python3 -c 'import secrets; print(secrets.token_urlsafe(32))'`. In the Saadi service's **Variables** tab, fill in the fields below. Enter the signing secret and bot token directly in Railway. For each person who should be able to chat with Saadi, add their Slack member ID to the project.
3. In Slack's **Event Subscriptions** or **App Manifest** settings, verify `https://saadi-production-a492ef0e.up.railway.app/slack/events` after the signing secret is set in Railway. The signing secret is under **Basic Information** and the bot token is under **OAuth & Permissions**. Slack's [auth.test method](https://docs.slack.dev/reference/methods/auth.test/) returns the workspace ID and the bot's member ID when called with the bot token. The installation page and Slack profiles can also supply the workspace and member IDs.
4. For channel chat, invite Saadi to the channel and add its ID in Railway. Replies in channels are visible to channel members. Start with a direct message for private project discussions.

| Railway variable | Value |
| --- | --- |
| `Saadi__Slack__TeamId` | Slack workspace ID |
| `Saadi__Slack__BotUserId` | The bot's Slack member ID, needed for channel mentions |
| `Saadi__Slack__BotToken` | Saadi app bot token |
| `Saadi__Slack__SigningSecret` | Saadi app signing secret |
| `Saadi__LocalProjects__ORDERS__Name` | A name she can use in chat, such as Orders |
| `Saadi__LocalProjects__ORDERS__WorkerToken` | The pairing token for this project |
| `Saadi__LocalProjects__ORDERS__SlackUserIds__0` | Her Slack member ID |
| `Saadi__LocalProjects__ORDERS__SlackChannelIds__0` | One approved channel ID, optional if she uses DMs |
| `Saadi__LocalProjects__ORDERS__AllowPatches` | `false` for investigations, `true` to enable optional local patch proposals |
| `Saadi__Demo` | `false` once Slack and the worker are set up |

The hosted Saadi service has one replica and a volume mounted at `/app/data`. Its persistent job file is `/app/data/jobs.json`. For a fresh deployment, attach that volume and set `RAILWAY_RUN_UID=0` so the entrypoint can initialize it before starting Saadi as the app user.

### Laptop worker and model

1. Save the [worker script](../tools/saadi_worker.py) and [example settings](worker.settings.example.json) together. Rename the settings copy to `saadi-worker.local.json` and set `projectRoot` to the specific project folder. For Hermes, also save the [Hermes runner](../tools/saadi_hermes.py) in that folder.
2. For Hermes, install Hermes Agent and create a dedicated profile once with `hermes profile create saadi --no-credentials`. Run `hermes -p saadi model` and choose a provider. Hermes offers **ChatGPT or Codex Subscription** through its own sign-in. Use the profile folder as `hermesHome` and the Python executable from your Hermes environment as `hermesPython`. On a standard macOS or Linux checkout, `~/.hermes/hermes-agent/scripts/run-in-hermes-env python -c 'import sys; print(sys.executable)'` shows the executable. With `model` blank, Saadi uses the profile's selected model. This integration was tested with Hermes Agent v0.23.4. [Hermes installation](https://hermes-agent.nousresearch.com/docs/getting-started/installation) · [Model providers](https://hermes-agent.nousresearch.com/docs/integrations/providers)
3. To use an existing Claude Code install for a personal setup, set `modelProvider` to `claude-code`. Open Claude Code on the laptop to finish its own sign-in and update it if needed. Leave `model` blank to use its default model. If the worker cannot find `claude`, set `claudeExecutable` to the full path. Saadi calls the installed binary on the laptop. Claude Code handles authentication directly. Use an Anthropic API key or a supported cloud provider for an integration serving other users. [Claude Code authentication guidance](https://code.claude.com/docs/en/legal-and-compliance#authentication-and-credential-use)
   - To use the Codex CLI directly, set `modelProvider` to `codex` and sign in to the CLI.
   - To use a model endpoint directly, set `modelProvider` to `chat-completions` and set `model` and `modelEndpoint`. An on-device endpoint such as `http://127.0.0.1:11434/v1/chat/completions` can process source on the laptop. For an approved hosted endpoint, set `SAADI_MODEL_API_KEY` in the worker's environment.
4. Set `SAADI_WORKER_TOKEN` in the worker terminal to the pairing token from Railway. Start the worker with Python 3.9 or later. On macOS or Linux, run `python3 saadi_worker.py --config saadi-worker.local.json`. On Windows, use `py -3 saadi_worker.py --config saadi-worker.local.json`. Leave the worker running while she wants replies. The one-time setup happens on the laptop. Day-to-day requests are ordinary Slack messages.

Saadi remembers the most recent five completed turns from the same user and conversation, within the last seven days. If more than one project is available and the target is unclear, Saadi asks which project to use. If the laptop is offline, the task waits for up to 24 hours. Slack shows **Waiting for your laptop to pick this up** and **I’m working on your request** while the task is active. Saadi replaces the status with the answer. Fast replies may appear directly.

The worker passes selected excerpts to the configured model only when needed. Hermes runs on the laptop with its native tools and memory off for Saadi turns. Saadi's project scope, conversation history, and feedback still come from the worker and Railway. A cloud model receives the excerpts Saadi supplies. The Slack and Railway services carry the request and answer.

## Watch it and ship improvements

Open the [Saadi Railway deployment](https://railway.com/project/fae5b388-6606-41d0-91d6-8dac42faca62) and search the logs for the job ID or `Slack delivery`. A job can finish before its reply goes through. `Slack result queued` records that the answer was saved. `Slack delivery sent` with `Stage=result` records Slack's acknowledgment. Retry entries show the reason and next attempt. A permanent error or an exhausted retry budget shows as `Slack delivery failed`. Delivery logs include the job ID and outcome and leave message content out.

The delivery queue uses the same persistent volume as local jobs. Temporary failures retry with increasing waits, including Slack's `Retry-After` when supplied. Keep the service at one replica so one worker publishes from that volume.

From the linked checkout, `railway logs --service saadi --environment production` streams the same logs. Make improvements in the existing Saadi repo, test them, and deploy with `railway up --service saadi --environment production`. When a change affects the worker, update the laptop's script copy too.
