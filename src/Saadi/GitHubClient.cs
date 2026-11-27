using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Saadi;

public sealed partial class GitHubClient(HttpClient http, Settings settings)
{
    private GitHubSettings Config => settings.GitHub;

    public async Task<RepoSnapshot> Snapshot(RepoSettings repo, string question, AuthenticationHeaderValue auth, CancellationToken ct,
        string? branch = null, string? expectedHead = null)
    {
        var version = branch is null ? await Version(repo.Name, auth, ct) : await ReadVersion(repo.Name, branch, auth, ct);
        if (expectedHead is not null && version.Commit != expectedHead)
            throw new IntegrationException("The pull request changed. Use a finding from the current review.");
        var entries = await Call(HttpMethod.Get, $"repos/{repo.Name}/git/trees/{version.Tree}?recursive=1", auth, null, ct);
        var words = Regex.Matches(question.ToLowerInvariant(), "[a-z][a-z0-9]{3,}")
            .Select(x => x.Value).Distinct().Take(48).ToArray();
        var eligible = entries.GetProperty("tree").EnumerateArray()
            .Where(x => x.GetProperty("type").GetString() == "blob")
            .Where(x => x.GetProperty("mode").GetString() == "100644")
            .Where(x => x.GetProperty("size").GetInt32() <= 26000)
            .Select(x => x.GetProperty("path").GetString()!)
            .Where(Paths.Context).ToHashSet(StringComparer.Ordinal);
        var focus = repo.FocusPaths.Where(eligible.Contains).ToArray();
        if (entries.GetProperty("truncated").GetBoolean() && focus.Length == 0)
            throw new IntegrationException("The repository tree was truncated before any configured focus path could be found.");
        var candidates = eligible
            .Where(path => !repo.FocusPaths.Contains(path, StringComparer.Ordinal))
            .OrderByDescending(path => Score(path, words))
            .ThenBy(path => path, StringComparer.Ordinal);
        var selected = focus.Concat(candidates.Take(10)).Distinct(StringComparer.Ordinal);
        var sources = new List<Source>();
        var size = 0;
        foreach (var path in selected)
        {
            if (sources.Count >= 8 || (sources.Count > 0 && size >= 22000)) break;
            var source = await File(repo.Name, version.Commit, path, auth, ct);
            if (source is null || size + source.Content.Length > 28000) continue;
            size += source.Content.Length;
            sources.Add(source);
        }
        return new(repo.Name, version.Branch, version.Commit, version.Tree, sources.ToArray(), branch is null);
    }

    public async Task<Source?> Wiki(WikiSettings wiki, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        var version = await Version(wiki.Repository, auth, ct);
        return await File(wiki.Repository, version.Commit, wiki.Path, auth, ct)
            ?? throw new IntegrationException("The mapped wiki page is not a readable text file.");
    }

    public async Task<AuthenticationHeaderValue> Authenticate(CancellationToken ct)
    {
        if (Config.Token.Length > 0) return new("Bearer", Config.Token);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(Config.PrivateKey.Replace("\\n", "\n", StringComparison.Ordinal));
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { iat = now - 60, exp = now + 540, iss = Config.AppId.ToString() }));
        var unsigned = $"{header}.{payload}";
        var signature = Base64Url(rsa.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var token = await Call(HttpMethod.Post, $"app/installations/{Config.InstallationId}/access_tokens",
            new("Bearer", $"{unsigned}.{signature}"), null, ct);
        return new("Bearer", token.GetProperty("token").GetString());
    }

    public Task<PublishedDraft> OpenFixDraft(RepoSnapshot repo, Ticket ticket, string summary,
        IReadOnlyDictionary<string, string> changes, string jobId, CancellationToken ct) =>
        Publish(repo, $"saadi/{ticket.Key.ToLowerInvariant()}-{jobId}",
            $"[{ticket.Key}] {Data.Clip(ticket.Title.ReplaceLineEndings(" "), 130)}",
            $"fix: proposed fix for {ticket.Key}",
            $"Source: {ticket.Url}\n\nProposed change:\n\n{Quote(summary)}\n\nVerification: Saadi tracks configured checks on this draft's commit. Review the diff before merging.",
            changes, ct);

    public Task<PublishedDraft> OpenWikiDraft(RepoSnapshot repo, string key, string path, string markdown,
        string summary, string jobId, CancellationToken ct) =>
        Publish(repo, $"saadi/wiki-{key.ToLowerInvariant()}-{jobId}", $"[{key}] Update project wiki",
            $"docs: update {key} project wiki",
            $"Proposed documentation changes:\n\n{Quote(summary)}\n\nVerify the cited sources before merging this page.",
            new Dictionary<string, string> { [path] = markdown }, ct);

    private async Task<PublishedDraft> Publish(RepoSnapshot repo, string branch, string title, string message, string body,
        IReadOnlyDictionary<string, string> changes, CancellationToken ct)
    {
        var auth = await Authenticate(ct);
        var prefix = $"repos/{repo.Name}";
        var head = repo.UseDefaultBranch ? await Version(repo.Name, auth, ct)
            : await ReadVersion(repo.Name, repo.Branch, auth, ct);
        if (head.Commit != repo.Commit || head.Branch != repo.Branch)
            throw new IntegrationException("The base branch changed during this job. Request the operation again.");

        var tree = await Call(HttpMethod.Post, $"{prefix}/git/trees", auth, new
        {
            base_tree = repo.Tree,
            tree = changes.Select(file => new { path = file.Key, mode = "100644", type = "blob", content = file.Value }).ToArray()
        }, ct);
        var commit = await Call(HttpMethod.Post, $"{prefix}/git/commits", auth, new
        {
            message,
            tree = tree.GetProperty("sha").GetString(),
            parents = new[] { repo.Commit }
        }, ct);
        var newHead = commit.GetProperty("sha").GetString()!;
        await Call(HttpMethod.Post, $"{prefix}/git/refs", auth, new { @ref = $"refs/heads/{branch}", sha = newHead }, ct);
        try
        {
            var pr = await Call(HttpMethod.Post, $"{prefix}/pulls", auth, new
            {
                title, head = branch, @base = repo.Branch, draft = true, body
            }, ct);
            return new(repo.Name, pr.GetProperty("number").GetInt32(), newHead, pr.GetProperty("html_url").GetString()!);
        }
        catch (Exception ex) when (ex is IntegrationException or HttpRequestException or JsonException)
        {
            throw new IntegrationException($"The branch {branch} was created, but GitHub did not confirm the draft pull request. Check the repository before retrying.");
        }
    }

    public async Task<WikiSnapshot> WikiDraftBase(WikiSettings wiki, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        var metadata = await Call(HttpMethod.Get, $"repos/{wiki.Repository}", auth, null, ct);
        if (!metadata.GetProperty("private").GetBoolean())
            throw new IntegrationException("Configure a private documentation repository for wiki drafts.");
        var version = await ReadVersion(wiki.Repository, metadata.GetProperty("default_branch").GetString()!, auth, ct);
        Source? page = null;
        var tree = await Call(HttpMethod.Get, $"repos/{wiki.Repository}/git/trees/{version.Tree}?recursive=1", auth, null, ct);
        var entries = tree.GetProperty("tree").EnumerateArray();
        var match = entries.FirstOrDefault(item => item.GetProperty("path").GetString() == wiki.Path);
        if (match.ValueKind == JsonValueKind.Undefined && tree.GetProperty("truncated").GetBoolean())
            throw new IntegrationException("Saadi could not verify whether the destination wiki page already exists.");
        if (match.ValueKind != JsonValueKind.Undefined)
        {
            if (match.GetProperty("mode").GetString() != "100644")
                throw new IntegrationException("The mapped wiki page is not a regular Markdown file.");
            page = await File(wiki.Repository, version.Commit, wiki.Path, auth, ct)
                ?? throw new IntegrationException("The mapped wiki page is not a readable Markdown file.");
        }
        return new(new(wiki.Repository, version.Branch, version.Commit, version.Tree, []), page);
    }

    private async Task<(string Branch, string Commit, string Tree)> Version(string repo, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        var metadata = await Call(HttpMethod.Get, $"repos/{repo}", auth, null, ct);
        return await ReadVersion(repo, metadata.GetProperty("default_branch").GetString()!, auth, ct);
    }

    private async Task<(string Branch, string Commit, string Tree)> ReadVersion(string repo, string branch, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        var commit = await Call(HttpMethod.Get, $"repos/{repo}/commits/{Paths.Encode(branch)}", auth, null, ct);
        return (branch, commit.GetProperty("sha").GetString()!, commit.GetProperty("commit").GetProperty("tree").GetProperty("sha").GetString()!);
    }

    private async Task<Source?> File(string repo, string commit, string path, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        var item = await Call(HttpMethod.Get, $"repos/{repo}/contents/{Paths.Encode(path)}?ref={commit}", auth, null, ct);
        if (item.ValueKind != JsonValueKind.Object || item.GetProperty("type").GetString() != "file" ||
            item.GetProperty("size").GetInt32() > 26000 || item.GetProperty("encoding").GetString() != "base64")
            return null;
        var content = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(item.GetProperty("content").GetString()!));
        return content.Contains('\0') ? null : new(repo, commit, path, content);
    }

    private Task<JsonElement> Call(HttpMethod method, string path, AuthenticationHeaderValue auth, object? body, CancellationToken ct) =>
        HttpJson.Send(http, method, HttpJson.Join(Config.ApiBase, path), auth, body, "GitHub", ct);

    private static int Score(string path, string[] words)
    {
        var normalized = path.ToLowerInvariant();
        return words.Count(normalized.Contains) * 8
            + (normalized.Contains("readme") ? 3 : 0)
            + (normalized.Contains("test") || normalized.Contains("spec") ? 2 : 0);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Quote(string value) => string.Join('\n', value.ReplaceLineEndings("\n").Split('\n')
        .Select(line => $"> {WebUtility.HtmlEncode(line).Replace("@", "&#64;", StringComparison.Ordinal)
            .Replace("!", "&#33;", StringComparison.Ordinal).Replace("[", "&#91;", StringComparison.Ordinal)}"));
}
