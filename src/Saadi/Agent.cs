namespace Saadi;

public sealed class Agent(Settings settings, JiraClient jira, GitHubClient gitHub, SlackClient slack,
    AzureLogsClient azure, IAgentModel model)
{
    public async Task<JobResult> Run(JobRequest request, CancellationToken ct)
    {
        var context = settings.Demo ? DemoContext(request.Ticket) : await LoadContext(request.Ticket, ct);
        var result = new JobResult(request.Id, request.Ticket, request.Action, "completed");
        if (request.Action == "investigate")
            return result with { Investigation = await Investigate(context, ct) };

        return result with { Fix = await PrepareFix(context, request.Id, ct) };
    }

    private async Task<ProjectContext> LoadContext(string key, CancellationToken ct)
    {
        var project = settings.Project(key) ?? throw new IntegrationException("No project is mapped for that ticket.");
        var ticket = await jira.Get(key, ct);
        var auth = await gitHub.Authenticate(ct);
        var question = $"{ticket.Title} {ticket.Description}";
        var repos = await Task.WhenAll(project.Repositories.Select(repo => gitHub.Snapshot(repo, question, auth, ct)));
        if (repos.All(repo => repo.Files.Length == 0))
            throw new IntegrationException("No source files matched. Configure focus paths for this project.");

        var wiki = project.Wiki is null ? null : await gitHub.Wiki(project.Wiki, auth, ct);
        var warnings = new List<string>();
        var slackNotes = await Optional(() => slack.Context(project.SlackChannels, key, ct), "Slack context was unavailable.");
        string[] azureNotes = project.AzureLogs is null
            ? [] : await Optional(() => azure.RecentExceptions(project.AzureLogs, ct), "Azure exception counts were unavailable.");
        return new(ticket, project.Name, repos, wiki, slackNotes, azureNotes, warnings.ToArray());

        async Task<string[]> Optional(Func<Task<string[]>> fetch, string warning)
        {
            try { return await fetch(); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IntegrationException or HttpRequestException or OperationCanceledException)
            {
                warnings.Add(warning);
                return [];
            }
        }
    }

    private async Task<InvestigationResult> Investigate(ProjectContext context, CancellationToken ct)
    {
        var finding = await model.Investigate(context, ct);
        var files = context.Repositories.SelectMany(r => r.Files).ToList();
        if (context.Wiki is { } wiki) files.Add(wiki);
        var valid = (finding.Citations ?? []).Take(20)
            .Select(citation => (Citation: citation, File: files.FirstOrDefault(file =>
                file.Repository == citation.Repository && file.Path == citation.Path)))
            .Where(match => match.File is not null && match.Citation.Line > 0 &&
                match.Citation.Line <= match.File.Content.Count(c => c == '\n') + 1)
            .Select(match => $"{match.File!.Url}#L{match.Citation.Line}").Distinct().Take(5);
        var links = new[] { context.Ticket.Url }.Concat(valid).ToArray();
        var warnings = context.Warnings.ToList();
        if (links.Length == 1) warnings.Add("The model did not supply a verifiable source citation.");
        if (string.IsNullOrWhiteSpace(finding.Cause))
            throw new IntegrationException("The AI provider did not return an investigation summary.");
        return new(Data.Clip(finding.Cause, 1600), Data.Clip(finding.Impact, 800),
            Data.Clip(finding.NextStep, 1000), links, false, warnings.ToArray());
    }

    private async Task<FixResult> PrepareFix(ProjectContext context, string jobId, CancellationToken ct)
    {
        var proposal = await model.ProposeFix(context, ct);
        var summary = Data.Clip(proposal.Summary, 1500);
        if (!proposal.Ready) return new(summary.Length > 0 ? summary : "The model did not find a safe, small fix.", null,
            "No code changes were published.");
        var repo = context.Repositories.SingleOrDefault(repo => repo.Name == proposal.Repository)
            ?? throw new IntegrationException("The model chose an unmapped repository.");
        var changes = PatchEdits.Apply(repo, proposal.Edits ?? []);
        if (settings.Demo)
            return new(summary, null, $"Demo verified that the proposed text applies to {changes.Count} file(s).");
        var url = await gitHub.OpenDraft(repo, context.Ticket, summary, changes, jobId, ct);
        return new(summary, url, "Draft created. Check the repository's CI and review the diff before merging.");
    }

    private static ProjectContext DemoContext(string key)
    {
        const string commit = "0000000000000000000000000000000000000000";
        var source = new Source("example/orders-web", commit, "src/orders.component.ts",
            "let loading = true;\nfunction onOrders(orders: unknown[]) {\n  if (!orders.length) return;\n  loading = false;\n}\n");
        return new(new(key, "Orders spinner never finishes", "Open Orders for a customer with no orders.",
                $"https://jira.example.com/browse/{key}", []), "Demo Orders",
            [new("example/orders-web", "main", commit, commit, [source])], null, [], [], []);
    }
}

internal static class PatchEdits
{
    public static IReadOnlyDictionary<string, string> Apply(RepoSnapshot repo, Edit[] edits)
    {
        if (edits.Length is < 1 or > 4) throw new IntegrationException("A fix must contain one to four edits.");
        var changes = new Dictionary<string, string>(StringComparer.Ordinal);
        var totalLength = 0;
        foreach (var edit in edits)
        {
            if (string.IsNullOrEmpty(edit.Path) || !Paths.Editable(edit.Path) || string.IsNullOrEmpty(edit.Before) ||
                edit.After is null || edit.Before == edit.After || edit.Before.Contains('\0') || edit.After.Contains('\0') ||
                (totalLength += edit.Before.Length + edit.After.Length) > 12000)
                throw new IntegrationException("The model proposed an invalid or out-of-scope edit.");
            var file = repo.Files.SingleOrDefault(file => file.Path == edit.Path)
                ?? throw new IntegrationException("The model proposed editing a file outside the loaded snapshot.");
            var content = changes.GetValueOrDefault(edit.Path, file.Content);
            var index = content.IndexOf(edit.Before, StringComparison.Ordinal);
            if (index < 0 || content.IndexOf(edit.Before, index + 1, StringComparison.Ordinal) >= 0)
                throw new IntegrationException("The proposed edit did not match a unique location in the source.");
            changes[edit.Path] = string.Concat(content.AsSpan(0, index), edit.After, content.AsSpan(index + edit.Before.Length));
        }
        if (changes.Any(change => repo.Files.Single(file => file.Path == change.Key).Content == change.Value))
            throw new IntegrationException("The proposed edits cancel each other out.");
        return changes;
    }
}
