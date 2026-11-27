using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Saadi;

internal static class GitHubWebhook
{
    public static async Task<IResult> Handle(HttpRequest request, Settings settings, JobQueue jobs, CancellationToken ct)
    {
        var secret = settings.GitHub.WebhookSecret;
        if (settings.Demo || secret.Length == 0) return Results.NotFound();
        if (!request.HasJsonContentType()) return Results.StatusCode(415);
        using var stream = new MemoryStream();
        await request.Body.CopyToAsync(stream, ct);
        var body = stream.ToArray();
        var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body);
        if (!Secure.Equals($"sha256={Convert.ToHexStringLower(digest)}", request.Headers["X-Hub-Signature-256"].ToString()))
            return Results.Unauthorized();
        var eventName = request.Headers["X-GitHub-Event"].ToString();
        if (eventName != "pull_request") return Results.Ok();
        try
        {
            using var payload = JsonDocument.Parse(body);
            var root = payload.RootElement;
            if (settings.GitHub.InstallationId > 0 &&
                (!root.TryGetProperty("installation", out var installation) ||
                installation.GetProperty("id").GetInt64() != settings.GitHub.InstallationId))
                return Results.StatusCode(403);

            var repo = root.GetProperty("repository");
            var name = repo.GetProperty("full_name").GetString() ?? "";
            var project = settings.ProjectForRepo(name);
            if (project is not { } mapped) return Results.Ok();
            name = mapped.Value.Repositories.Single(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Name;
            var pull = root.GetProperty("pull_request");
            var head = pull.GetProperty("head");
            var branch = head.GetProperty("ref").GetString() ?? "";
            var sha = head.GetProperty("sha").GetString() ?? "";
            var baseBranch = pull.GetProperty("base").GetProperty("ref").GetString() ?? "";
            var number = root.GetProperty("number").GetInt32();
            var eventAction = root.GetProperty("action").GetString();
            if (!Data.IsHead(sha) || number < 1 || baseBranch.Length is < 1 or > 250) return Results.BadRequest();
            if (branch.StartsWith("saadi/", StringComparison.Ordinal) && eventAction != "closed") return Results.Ok();

            string? jobAction = null;
            if (mapped.Value.ReviewPullRequests && eventAction is "opened" or "reopened" or "synchronize" or "ready_for_review" &&
                !pull.GetProperty("draft").GetBoolean())
                jobAction = "review";
            if (mapped.Value.WikiOnMerge && eventAction == "closed" && pull.GetProperty("merged").GetBoolean() &&
                baseBranch == repo.GetProperty("default_branch").GetString())
                jobAction = "wiki";
            if (jobAction is null) return Results.Ok();

            var target = new PullTarget(name, number, sha, baseBranch);
            var job = jobs.Submit(mapped.Key, jobAction, "github", null, target, $"{jobAction}:{name}:{number}:{sha}:{baseBranch}");
            return job is null ? Results.StatusCode(503) : Results.Accepted(null, new { job.Id });
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return Results.BadRequest();
        }
    }
}
