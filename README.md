# Saadi

Saadi is a Slack work companion for Angular and .NET projects. Message it or tag it to ask a question, discuss work, or have it look at the code. Give it a Jira ticket and it gathers project documentation and source code, asks a model for an explanation, and returns a report with links. Saadi also reviews pull request changes for functional bugs. A separate fix request can prepare a draft pull request and report its test results. The project wiki is shared across the mapped projects. Developers can label results as confirmed bugs or false alarms so Saadi can revisit related cases with that context.

## Try it locally

Install the .NET 10 SDK. Demo mode uses an example bug and a built-in model response, so it needs no credentials. Leave this process running:

```sh
Saadi__Demo=true dotnet run --project src/Saadi --urls http://127.0.0.1:8080
```

Start a job from a second terminal:

```sh
curl -i -X POST http://127.0.0.1:8080/api/jobs \
  -H 'Content-Type: application/json' \
  -d '{"ticket":"APP-123","action":"investigate"}'
```

Open the URL from the response’s `Location` header on the same server to see the result. Try `"action":"fix"` to see the demo proposal. Demo mode uses sample links, keeps its data in memory, and returns canned model responses.

### Use real projects from your computer

Follow the project setup below, fill in the API key, and keep the service bound to your computer:

```sh
ASPNETCORE_ENVIRONMENT=Local Saadi__JobStorePath="$PWD/data/jobs.json" \
  dotnet run --project src/Saadi --urls http://127.0.0.1:8080
```

Use the same commands as the demo and include `Authorization: Bearer YOUR_API_KEY` on API requests. This runs investigations, requested fixes, wiki drafts, and feedback with no Azure hosting. The service uses your network connection to read real Jira and GitHub data and call the model. You can point Saadi at a model running on your computer if it serves an OpenAI-compatible chat endpoint. Your application code and wiki are read from the mapped GitHub repositories, so changes only in a local checkout are outside this workflow.

A Slack bot token can read mapped Slack discussions from a local installation. Slack slash commands and automatic GitHub reviews need inbound webhooks. For a local pilot, forward those signed webhooks to the service through a trusted HTTPS tunnel. Job processing and notifications run while your computer and Saadi are running. Azure Monitor context uses an Azure managed identity and can be left unset for local use.

## Connect code that lives on someone's laptop

Saadi responds to direct messages and channel mentions, follows the thread, and can run on Hermes Agent with the laptop owner's chosen model. The worker reads the selected folder when a question needs project context. Slack shows progress and Railway shows whether the reply was delivered or needs a retry. [Slack and laptop setup guide](docs/laptop-worker.md)

## Connect one real project

1. Copy [the example settings](docs/settings.example.json) to `src/Saadi/appsettings.Local.json`. Use `ASPNETCORE_ENVIRONMENT=Local` when starting that configuration. In Azure, set configuration through environment variables and secret references. In environment variable names, a double underscore separates each level, for example `Saadi__Jira__Token`. Keep credentials out of the repository.
2. Set the Jira Cloud site and a credential with access to the pilot project. Fill in both email and API token for Jira site basic authentication, or leave email blank to use an OAuth bearer token and set the base URL to its authorized Jira API origin, including the site path where required. Set `BrowseBaseUrl` to the Jira website if it differs from the API base. OAuth tokens configured this way must be kept current.
3. Install a GitHub App on the chosen code repositories and wiki repository. Supply the app ID, installation ID, and PEM private key. Grant **Contents read** for investigation. **Contents write** and **Pull requests write** on the code repositories are required to create fixes. The GitHub App is preferred. For a local pilot, a fine-grained token covering the same repositories also works.
4. Configure an OpenAI-compatible **chat completions endpoint** and model name. Use the full endpoint URL, including the chat completions path. Set `ApiKey` as required by the provider. `ApiKeyHeader` defaults to a bearer Authorization header. For a provider using an `api-key` header, set that header name instead. Other APIs can implement the `IAgentModel` interface.
5. Under `Projects`, map the Jira project key to its GitHub repositories, important source or test paths, and wiki page. Put the wiki page in a private docs repository using [this template](docs/project-wiki-template.md). Keep environment-specific settings and credentials in the service configuration.
6. Enable Slack or the HTTP API. For the API set a separate API key at least 24 characters long, and send `Authorization: Bearer <key>` on both job routes. The API key represents one trusted operator and can access all mapped projects.
7. Once investigations work, enable `AllowFix` for the project and grant write access to its code repositories. Set each repository's `RequiredChecks` to the exact names of the checks that build and test that project. Schedule those checks for draft PRs and Saadi branches. Grant **Checks read** to the GitHub App. `CheckApp` defaults to `github-actions`.
8. Set `JobStorePath` to a writable path reserved for Saadi. The service saves recent requests, results, and pending checks there and saves feedback in a separate file at the same path plus `.feedback.json`. Back up both files. Neither file belongs in Git.

### Slack

Create an internal Slack app with a `/bug` slash command. Set its Request URL to `https://YOUR-HOST/slack/commands`. Add the bot scopes `commands`, `chat:write` and `im:write`, plus `channels:history` or `groups:history` for the channels it should read. Install the app, invite it to those channels, and configure workspace ID, bot token, signing secret, project channel IDs, and the Slack member IDs who can investigate or request fixes. A project fix requester can also investigate. Choose users who already have access to the mapped Jira and Slack content.

- `/bug investigate APP-123` queues a report.
- `/bug fix APP-123` queues a draft pull request and tracks its configured checks.
- `/bug fix-review REVIEW_ID:1` requests a fix for a numbered finding from a Saadi PR review.
- `/bug wiki APP` drafts or refreshes the project’s wiki page.
- `/bug status JOB_ID` shows the requester's current result. Saadi also sends private messages when it creates a fix draft and when verification finishes.

Saadi loads recent messages mentioning the exact ticket key and a bounded set of replies from those Slack threads. If the Slack app cannot read replies, Saadi reports that the context is incomplete. The members listed in `SlackFixUserIds` can request code fixes and, when enabled, wiki drafts.

### Automatic PR reviews and wiki drafts

Set the GitHub App webhook URL to `https://YOUR-HOST/github/webhook`, configure the same webhook secret in GitHub and Saadi, and subscribe the app to **Pull request** events. Use a secret of at least 24 characters. The app needs **Contents read** and **Pull requests write** for automated reviews. Enable `ReviewPullRequests` on each project that should receive them.

Saadi reviews opened, reopened, updated, and newly ready pull requests. It checks the changed lines, makes a second pass to challenge candidates, and posts a comment only when a finding survives. Every comment links to the reviewed commit. For a PR from a branch in the mapped repository, a fix request opens a separate draft against that branch. For pull requests from forks, people can still read the review and apply changes on their fork.

To maintain the wiki, map a distinct Markdown file for each project in a separate private documentation repository. Enable `AllowWikiDrafts` and grant the app **Contents write** and **Pull requests write** on that repository. `/bug wiki APP` or an API request with `{"action":"wiki","ticket":"APP"}` drafts the initial page or updates an existing one. Optionally enable `WikiOnMerge` to consider documentation updates after a code PR merges into the default branch. Wiki changes arrive as separate draft pull requests with links to the source.

The trusted HTTP operator can use `GET /api/jobs` to see recent API and GitHub webhook jobs. For a review fix, submit `{"action":"fix-review","ticket":"REVIEW_ID:1"}` to `POST /api/jobs`.

### Learn from feedback

Use the job ID for a Jira investigation or the numbered reference shown in a Saadi PR review.

```text
/bug feedback JOB_ID confirmed The regression test reproduces the stuck loading state.
/bug feedback REVIEW_ID:1 false-alarm The page intentionally waits for the user to apply a filter.
```

A reason must be 8–500 characters. Describe the expected behavior or the test evidence. A project can grant feedback access through `SlackFeedbackUserIds`. Members in `SlackFixUserIds` can also give feedback. Slack investigations are rated by the requester when that requester has feedback access. Published PR findings can be rated by the project's authorized reviewers.

From the local API, use `PUT /api/feedback/REFERENCE` with `{"verdict":"confirmed","reason":"The regression test reproduces the stuck loading state."}`. Use `GET /api/feedback/REFERENCE` to see the verdict and reviewer count. Authenticate with the API key in live mode.

Saadi keeps one current verdict per reviewer per finding, so a reviewer can change their mind. It skips disputed findings when choosing lessons. Future Jira investigations receive relevant feedback from the same project. The final check on a new PR review uses related feedback from the same repository to challenge its candidates. Feedback reasons stay out of published PR comments. Saadi still evaluates current evidence and uses the same model; feedback does not retrain it.

### Azure

The repository includes a Dockerfile for one Azure Container Apps replica. Build the container, set ingress to port 8080, and use `/health` as the health check. Keep one replica and mount a persistent volume writable by the container's app user. For example, mount it at `/state` and set `Saadi__JobStorePath=/state/jobs.json`. Use a deployment that starts a single writer. Queued jobs and pending checks resume after a restart. If a job was publishing to GitHub during the restart, check its branch or review before retrying.

To include Azure Monitor context, add `AzureLogs` to the mapped project with its Log Analytics `WorkspaceId` and Application Insights `AppRole` name. Enable the Container App system-assigned identity and grant it permission to query the mapped workspace. Saadi includes recent exception counts by type for the application role as background context. It labels them as unrelated to a specific ticket unless evidence connects them.

## Verification and scope

- Ticket reports explain the likely cause, impact, and next step. Source links point at the commit Saadi read. A citation confirms the file and line are real. Use a test to confirm the behavior.
- Fixes cover one repository and existing source or test files. Saadi verifies that each edit applies to a unique location before it opens a draft. Use project CI to build and run the application tests. Saadi runs no model-generated shell commands.
- A fix receives a **passed** result only when all configured check names from the configured GitHub app pass on the draft commit. Missing checks are retried until the verification window ends. Skipped checks or a moved draft head do not count as success. A passed check confirms the configured CI result.
- The PR reviewer reads a bounded part of each diff and evaluates ordinary application bugs. Jira, Slack, wiki, and source snippets can go to the configured model when relevant. Choose a provider approved to handle that project's material.
- The UI is Slack, with an HTTP API for tools and automation. Keep production writes disabled until the project mappings, model, and draft test checks have been verified in a pilot.

## Verify

```sh
dotnet build src/Saadi --configuration Release
python3 tests/smoke.py
python3 tests/local_worker.py
```

The smoke test runs the service against local substitutes for Jira, GitHub, Slack, and the model. It covers ticket investigation, Slack threads, review comments, fix drafts and check outcomes, job recovery across restart, wiki drafts, and feedback retrieval and isolation.
