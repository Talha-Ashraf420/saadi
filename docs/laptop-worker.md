# Talk to Saadi in Slack

Message Saadi just as you would message a teammate. In a direct message, write normally. In an approved channel, tag **@Saadi** once, then reply in the same thread. The laptop worker uses the recent conversation to understand follow-ups such as “Where exactly?” or “Can you explain that more simply?”

Try a few ordinary messages:

> Hi Saadi, help me plan what to work on today.

> @Saadi, can you look at why the orders page keeps loading?

> Where is that handled in the backend?

> That turned out to be a false alarm because the page intentionally waits for filters.

Saadi on Railway receives the message. A worker running on the project owner's laptop picks it up over HTTPS. The worker asks its model whether it can reply directly or needs to read the selected folder. It can also prepare a local patch when asked and enabled. The patch stays on the laptop for the owner to review and apply. She can use an ordinary project folder.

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

1. Download [the worker script](../tools/saadi_worker.py) and [the example settings](worker.settings.example.json) to a tools folder. Rename the settings copy to `saadi-worker.local.json` and set `projectRoot` to the specific project folder.
2. For Codex, install and sign in to the [Codex CLI](https://learn.chatgpt.com/docs/auth#codex-cli) once and leave `modelProvider` set to `codex`. With the model name blank, the CLI chooses its default model. The worker invokes Codex in a separate empty folder and supplies selected excerpts as needed. The CLI keeps its authentication on the laptop. Codex normally calls OpenAI over the internet.
3. For another model, set `modelProvider` to `chat-completions` and set `model` and `modelEndpoint`. For example, an on-device model exposed at `http://127.0.0.1:11434/v1/chat/completions` can process source on the laptop. If using an approved hosted model, put its bearer API key in `SAADI_MODEL_API_KEY`.
4. Set `SAADI_WORKER_TOKEN` in the worker terminal to the pairing token from Railway. Start the worker with Python 3.9 or later. On macOS or Linux, run `python3 saadi_worker.py --config saadi-worker.local.json`. On Windows, use `py -3 saadi_worker.py --config saadi-worker.local.json`. Leave the worker running while she wants replies. The one-time setup happens on the laptop. Day-to-day requests are ordinary Slack messages.

Saadi remembers the most recent five completed turns from the same user and conversation, within the last seven days. If more than one project is available and the target is unclear, Saadi asks which project to use. If the laptop is offline, a task waits for up to 24 hours. General answers usually need no source files. Requests and summaries travel through Slack and Railway, while source excerpts go to the model chosen on the laptop when needed.

## Watch it and ship improvements

Open [Saadi on Railway](https://railway.com/project/fae5b388-6606-41d0-91d6-8dac42faca62) and open the deployment logs. You can see when each message was accepted, when the laptop picked it up, and whether it finished as a general reply, project answer, patch, or feedback. The operational logs record job status and type. Slack shows the conversation.

From the linked checkout, `railway logs --service saadi --environment production` streams the same logs. Make improvements in the existing Saadi repo, test them, and deploy with `railway up --service saadi --environment production`. When a change affects the worker, update the laptop's script copy too.
