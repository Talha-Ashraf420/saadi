# Saadi

Saadi is a .NET assistant for investigating bugs in Angular and .NET projects. Give it a Jira ticket and it gathers project documentation and source code, asks a model for an explanation, and returns a report with links. A separate fix request can produce a draft GitHub pull request for a developer to review.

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

Open the URL from the response’s `Location` header on the same server to see the result. Try `"action":"fix"` to see the demo proposal. Demo mode is local only and uses sample links.

## Connect one real project

1. Copy [the example settings](docs/settings.example.json) to `src/Saadi/appsettings.Local.json`. Use `ASPNETCORE_ENVIRONMENT=Local` when starting that configuration. In Azure, set configuration through environment variables and secret references. In environment variable names, a double underscore separates each level, for example `Saadi__Jira__Token`. Keep credentials out of the repository.
2. Set the Jira Cloud site and a credential with access to the pilot project. Fill in both email and API token for Jira site basic authentication, or leave email blank to use an OAuth bearer token and set the base URL to its authorized Jira API origin, including the site path where required. Set `BrowseBaseUrl` to the Jira website if it differs from the API base. OAuth tokens configured this way must be kept current.
3. Install a GitHub App on the chosen code repositories and wiki repository. Supply the app ID, installation ID, and PEM private key. Grant **Contents read** for investigation. **Contents write** and **Pull requests write** on the code repositories are required to create fixes. The GitHub App is preferred. For a local pilot, a fine-grained token covering the same repositories also works.
4. Configure an OpenAI-compatible **chat completions endpoint** and model name. Use the full endpoint URL, including the chat completions path. Set `ApiKey` as required by the provider. `ApiKeyHeader` defaults to a bearer Authorization header. For a provider using an `api-key` header, set that header name instead. Other APIs can implement the `IAgentModel` interface.
5. Under `Projects`, map the Jira project key to its GitHub repositories, important source or test paths, and wiki page. Put the wiki page in a private docs repository using [this template](docs/project-wiki-template.md). Keep environment-specific settings and credentials in the service configuration.
6. Enable Slack or the HTTP API. For the API set a separate API key at least 24 characters long, and send `Authorization: Bearer <key>` on both job routes. The API key represents one trusted operator and can access all mapped projects.
7. Leave fix publishing disabled during first setup. Once you have verified investigations, set `AllowFix` for the pilot project and grant write access to its code repositories. A fix request is the instruction to open a draft.

### Slack

Create an internal Slack app with a `/bug` slash command. Set its Request URL to `https://YOUR-HOST/slack/commands`. Add the bot scopes `commands`, `chat:write` and `im:write`, plus `channels:history` or `groups:history` for the channels it should read. Install the app, invite it to those channels, and configure workspace ID, bot token, signing secret, project channel IDs, and the Slack member IDs who can investigate or request fixes. A project fix requester can also investigate. Choose users who already have access to the mapped Jira and Slack content.

- `/bug investigate APP-123` queues a report.
- `/bug fix APP-123` queues a draft pull request.
- `/bug status JOB_ID` shows the requester’s current result. Completed jobs are also delivered in a private Slack message.

Saadi reads recent top-level messages mentioning the exact ticket key in mapped channels. It limits the amount loaded per investigation.

### Azure

The repository includes a Dockerfile for one Azure Container Apps replica. Build the container, set ingress to port 8080, and use `/health` as the health check. Keep one replica running because the first version stores jobs in memory. The job queue and recent results reset on restart.

To include Azure Monitor context, add `AzureLogs` to the mapped project with its Log Analytics `WorkspaceId` and Application Insights `AppRole` name. Enable the Container App system-assigned identity and grant it permission to query the mapped workspace. Saadi includes recent exception counts by type for the application role as background context. It labels them as unrelated to a specific ticket unless evidence connects them.

## What the first version covers

- Investigations start from a Jira ticket. Code is selected from configured focus paths and a small set of filenames matching the ticket text. Source links point at the commit that Saadi read.
- Fixes cover one repository and existing source or test files. Saadi verifies that each edit applies to a unique location before creating a branch. The draft PR shows the proposed code and your existing CI can verify it. Saadi does not run applications or model-generated commands.
- Jira, Slack, wiki, and code snippets are sent to the configured model when relevant. Use a provider approved to handle that project’s material.
- The initial interface is Slack and an HTTP API. The app is ready to package for Azure. A standalone Angular dashboard, automatic pull request reviews, and a persistent queue are follow-up work.

## Verify

```sh
dotnet build src/Saadi --configuration Release
python3 tests/smoke.py
```

The smoke test runs the actual service against local substitutes for Jira, GitHub, Slack, and the model. It tests both the investigation and the draft pull request request.
