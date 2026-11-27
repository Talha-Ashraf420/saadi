namespace Saadi;

public sealed partial class Agent
{
    public async Task<Verification> VerifyDraft(PublishedDraft draft, CancellationToken ct)
    {
        var repository = settings.ProjectForRepo(draft.Repository)?.Value.Repositories
            .SingleOrDefault(repo => repo.Name.Equals(draft.Repository, StringComparison.OrdinalIgnoreCase));
        if (repository is null || repository.RequiredChecks.Length == 0)
            return new("unverified", "The project no longer has required checks for this repository.", []);
        return await gitHub.CheckDraft(draft, repository, ct);
    }

    private async Task<ReviewResult> Review(JobRequest request, CancellationToken ct)
    {
        var target = request.Pull ?? throw new IntegrationException("The review is missing a pull request.");
        var config = settings.Projects.GetValueOrDefault(request.Ticket);
        if (config?.ReviewPullRequests != true ||
            !config.Repositories.Any(repo => repo.Name.Equals(target.Repository, StringComparison.OrdinalIgnoreCase)))
            throw new IntegrationException("Automatic review is disabled for this repository.");
        var auth = await gitHub.Authenticate(ct);
        var pull = await gitHub.PullChanges(target, false, auth, ct);
        if (pull is null) return new(null, [], "The pull request changed or closed before review.", false);
        if (!pull.Files.Any(file => file.AddedLines.Length > 0))
            return new(pull.Url, [], "There were no supported added lines to review.", false);

        var proposed = await model.Review(pull, ct);
        var candidates = (proposed.Findings ?? []).OfType<ReviewSuggestion>().Take(15)
            .Where(item => item.Path is not null && !string.IsNullOrWhiteSpace(item.Problem) &&
                !string.IsNullOrWhiteSpace(item.Impact) && !string.IsNullOrWhiteSpace(item.Test) &&
                pull.Files.Any(file => file.Path == item.Path && file.AddedLines.Contains(item.Line)))
            .DistinctBy(item => (item.Path, item.Line)).Take(5).ToArray();
        // Only the confirmation model sees feedback. Its output can select existing findings, not disclose notes.
        var confirmation = candidates.Length == 0 ? new ReviewConfirmation([])
            : await model.ConfirmReview(pull, candidates, feedback.ForReview(request.Ticket, target.Repository, candidates), ct);
        var findings = (confirmation.Confirmed ?? []).Distinct().Where(index => index >= 0 && index < candidates.Length)
            .Select(index => candidates[index])
            .Select(item => new ReviewFinding(item.Path, item.Line,
                $"https://github.com/{target.Repository}/blob/{target.Head}/{Paths.Encode(item.Path)}#L{item.Line}",
                Data.Clip(item.Problem, 700), Data.Clip(item.Impact, 550), Data.Clip(item.Test, 550))).ToArray();
        var message = findings.Length == 0 ? "Saadi found no reportable functional bugs in the reviewed lines."
            : "These findings were checked against the changed lines. No project tests ran as part of this review.";
        if (pull.Limited) message += " This review covers only part of the diff.";
        var result = new ReviewResult(pull.Url, findings, message, false);
        if (findings.Length == 0) return result;
        return await gitHub.PublishReview(pull, result, request.Id, auth, ct) ? result with { Published = true }
            : result with { Message = "The pull request changed before Saadi could post this review." };
    }

    private async Task<ProjectContext> LoadReviewFix(string key, ReviewFixTarget review, CancellationToken ct)
    {
        var project = settings.Projects.GetValueOrDefault(key);
        var repo = project?.Repositories.SingleOrDefault(repo => repo.Name == review.Pull.Repository);
        if (project?.AllowFix != true || repo is null)
            throw new IntegrationException("Fixes are disabled for the reviewed repository.");
        var auth = await gitHub.Authenticate(ct);
        var branch = await gitHub.FixablePullBranch(review.Pull, auth, ct);
        var selected = new RepoSettings
        {
            Name = repo.Name,
            FocusPaths = new[] { review.Finding.Path }.Concat(repo.FocusPaths).Distinct(StringComparer.Ordinal).Take(12).ToArray()
        };
        var issue = review.Finding;
        var ticket = new Ticket($"{key}-PR-{review.Pull.Number}", issue.Problem,
            $"{issue.Path}:{issue.Line}\n{issue.Problem}\nImpact: {issue.Impact}\nSuggested test: {issue.Test}", branch.Url, []);
        var source = await gitHub.Snapshot(selected, ticket.Description, auth, ct, branch.Branch, review.Pull.Head);
        if (!source.Files.Any(file => file.Path == issue.Path))
            throw new IntegrationException("Saadi could not read the file cited in the review.");
        return new(ticket, project.Name, [source], null, [], [], []);
    }

    private async Task<WikiResult> UpdateWiki(JobRequest request, CancellationToken ct)
    {
        var key = request.Ticket;
        if (settings.Demo)
        {
            var example = await model.Wiki(new("Demo Orders", key, DemoContext("APP-123").Repositories, null, null), ct);
            return new(example.Summary, null);
        }

        var project = settings.Projects.GetValueOrDefault(key);
        if (project?.AllowWikiDrafts != true || project.Wiki is not { } wiki)
            throw new IntegrationException("Wiki drafts are disabled for this project.");
        var auth = await gitHub.Authenticate(ct);
        PullSnapshot? merged = null;
        if (request.Pull is { } change)
        {
            if (!project.WikiOnMerge || !project.Repositories.Any(repo => repo.Name.Equals(change.Repository, StringComparison.OrdinalIgnoreCase)))
                throw new IntegrationException("Wiki updates on merge are disabled for this repository.");
            merged = await gitHub.PullChanges(change, true, auth, ct);
            if (merged is null || merged.Files.Length == 0)
                return new("There were no supported merged changes to document.", null);
        }

        var wikiBase = await gitHub.WikiDraftBase(wiki, auth, ct);
        var repos = await Task.WhenAll(project.Repositories.Select(repo => gitHub.Snapshot(repo,
            $"{project.Name} architecture setup tests {merged?.Title}", auth, ct)));
        var proposal = await model.Wiki(new(project.Name, key, repos, wikiBase.Page, merged), ct);
        if (!proposal.Changed) return new("Saadi did not identify a documentation change.", null);
        if (string.IsNullOrWhiteSpace(proposal.Markdown) || !proposal.Markdown.TrimStart().StartsWith("# ", StringComparison.Ordinal)
            || proposal.Markdown.Length > 22000 || proposal.Markdown.Contains('\0'))
            throw new IntegrationException("The model did not return a valid Markdown page.");
        var markdown = proposal.Markdown.TrimEnd();
        if (wikiBase.Page?.Content.TrimEnd() == markdown) return new("The wiki page is already current.", null);
        var sources = repos.SelectMany(repo => repo.Files).Take(12).Select(file => $"- [{file.Repository}/{file.Path}]({file.Url})");
        if (merged is not null) sources = sources.Prepend($"- [Merged pull request]({merged.Url})");
        markdown += $"\n\n## Code used for this draft\n\n{string.Join('\n', sources)}\n";
        var summary = Data.Clip(proposal.Summary, 1000);
        var draft = await gitHub.OpenWikiDraft(wikiBase.Repo, key, wiki.Path, markdown, summary, request.Id, ct);
        return new(summary, draft.Url);
    }
}
