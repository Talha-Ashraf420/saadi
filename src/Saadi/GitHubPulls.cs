using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Saadi;

public sealed partial class GitHubClient
{
    public async Task<PullSnapshot?> PullChanges(PullTarget target, bool merged, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        var prefix = $"repos/{target.Repository}/pulls/{target.Number}";
        var pull = await Call(HttpMethod.Get, prefix, auth, null, ct);
        if (pull.GetProperty("head").GetProperty("sha").GetString() != target.Head ||
            pull.GetProperty("base").GetProperty("ref").GetString() != target.BaseBranch ||
            (merged ? !pull.GetProperty("merged").GetBoolean() : pull.GetProperty("state").GetString() != "open"))
            return null;

        var files = await Call(HttpMethod.Get, $"{prefix}/files?per_page=50", auth, null, ct);
        var selected = new List<PullFile>();
        var limited = pull.GetProperty("changed_files").GetInt32() > files.GetArrayLength();
        var size = 0;
        foreach (var file in files.EnumerateArray())
        {
            var path = file.GetProperty("filename").GetString()!;
            if (!Paths.Context(path)) continue;
            var patch = file.TryGetProperty("patch", out var value) ? value.GetString() : null;
            if (string.IsNullOrWhiteSpace(patch) || patch.Length > 12000 || size + patch.Length > 42000 || selected.Count >= 15)
            {
                limited = true;
                continue;
            }
            selected.Add(new(path, patch, AddedLines(patch)));
            size += patch.Length;
        }
        return new(target, pull.GetProperty("title").GetString()!, pull.GetProperty("html_url").GetString()!, selected.ToArray(), limited);
    }

    public async Task<(string Branch, string Url)> FixablePullBranch(PullTarget target, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        var pull = await Call(HttpMethod.Get, $"repos/{target.Repository}/pulls/{target.Number}", auth, null, ct);
        var head = pull.GetProperty("head");
        if (pull.GetProperty("state").GetString() != "open" || head.GetProperty("sha").GetString() != target.Head)
            throw new IntegrationException("The pull request changed or closed. Ask for a fix from the latest review.");
        var sourceRepo = head.GetProperty("repo");
        if (sourceRepo.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !target.Repository.Equals(sourceRepo.GetProperty("full_name").GetString(), StringComparison.OrdinalIgnoreCase))
            throw new IntegrationException("Saadi can prepare a follow-up draft only for a branch in the mapped repository.");
        return (head.GetProperty("ref").GetString()!, pull.GetProperty("html_url").GetString()!);
    }

    public async Task<bool> PublishReview(PullSnapshot snapshot, ReviewResult result, string reviewId,
        AuthenticationHeaderValue auth, CancellationToken ct)
    {
        var target = snapshot.Target;
        var pull = await Call(HttpMethod.Get, $"repos/{target.Repository}/pulls/{target.Number}", auth, null, ct);
        if (pull.GetProperty("head").GetProperty("sha").GetString() != target.Head ||
            pull.GetProperty("state").GetString() != "open" ||
            pull.GetProperty("base").GetProperty("ref").GetString() != target.BaseBranch)
            return false;

        var findings = result.Findings.Select((item, index) =>
            $"**{index + 1}. [{item.Path}:{item.Line}]({item.Url})**\n{Quote(item.Problem)}\n\nImpact\n{Quote(item.Impact)}\n\nSuggested test\n{Quote(item.Test)}\n\nRequest a fix in Slack with `/bug fix-review {reviewId}:{index + 1}`. Record the outcome with `/bug feedback {reviewId}:{index + 1} confirmed|false-alarm REASON`.");
        var body = $"### Saadi bug review\n\nCommit `{target.Head}`\n\n{result.Message}\n\n{string.Join("\n\n", findings)}";
        await Call(HttpMethod.Post, $"repos/{target.Repository}/issues/{target.Number}/comments", auth, new { body }, ct);
        return true;
    }

    public async Task<Verification> CheckDraft(PublishedDraft draft, RepoSettings config, CancellationToken ct)
    {
        var auth = await Authenticate(ct);
        var repo = $"repos/{draft.Repository}";
        var pull = await Call(HttpMethod.Get, $"{repo}/pulls/{draft.Number}", auth, null, ct);
        if (pull.GetProperty("head").GetProperty("sha").GetString() != draft.Head)
            return new("superseded", "The draft now points to a different commit. The original fix was not verified.", []);

        var results = new List<CheckEvidence>();
        foreach (var expected in config.RequiredChecks.Distinct(StringComparer.Ordinal))
        {
            var response = await Call(HttpMethod.Get,
                $"{repo}/commits/{draft.Head}/check-runs?filter=latest&per_page=100&check_name={Uri.EscapeDataString(expected)}", auth, null, ct);
            var match = response.GetProperty("check_runs").EnumerateArray()
                .Where(check => check.GetProperty("name").GetString() == expected &&
                    check.GetProperty("head_sha").GetString() == draft.Head &&
                    check.GetProperty("app").ValueKind == System.Text.Json.JsonValueKind.Object &&
                    check.GetProperty("app").GetProperty("slug").GetString() == config.CheckApp)
                .OrderByDescending(check => check.GetProperty("id").GetInt64()).FirstOrDefault();
            if (match.ValueKind == System.Text.Json.JsonValueKind.Undefined)
            {
                results.Add(new(expected, "missing", null));
                continue;
            }
            var state = match.GetProperty("status").GetString() == "completed"
                ? match.GetProperty("conclusion").GetString() ?? "unknown" : "pending";
            var url = match.TryGetProperty("html_url", out var link) ? link.GetString() : null;
            results.Add(new(expected, state, url));
        }

        if (results.Any(result => result.State is "failure" or "timed_out" or "cancelled" or "action_required" or "startup_failure"))
            return new("failed", "At least one configured check failed on the draft commit.", results.ToArray());
        if (results.All(result => result.State == "success"))
            return new("passed", "All configured checks passed on the draft commit. Review the change before merging.", results.ToArray());
        if (results.Any(result => result.State is "missing" or "pending"))
            return pull.GetProperty("state").GetString() == "closed"
                ? new("unverified", "The pull request closed before all configured checks completed.", results.ToArray())
                : new("pending", "Waiting for the configured checks on the draft commit.", results.ToArray());
        return new("unverified", "At least one configured check was skipped, neutral, or otherwise did not pass.", results.ToArray());
    }

    private static int[] AddedLines(string patch)
    {
        var lines = new List<int>();
        var current = 0;
        foreach (var line in patch.Split('\n'))
        {
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                var header = HunkHeader().Match(line);
                current = header.Success && int.TryParse(header.Groups[2].Value, out var start) ? start : 0;
            }
            else if (current > 0 && line.StartsWith('+'))
                lines.Add(current++);
            else if (current > 0 && line.StartsWith(' '))
                current++;
        }
        return lines.ToArray();
    }

    [GeneratedRegex(@"^@@ -\d+(,\d+)? \+(\d+)(,\d+)? @@")]
    private static partial Regex HunkHeader();
}
