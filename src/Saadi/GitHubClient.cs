using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Saadi;

public sealed class GitHubClient(HttpClient http, Settings settings)
{
    private GitHubSettings Config => settings.GitHub;

    public async Task<RepoSnapshot> Snapshot(RepoSettings repo, string question, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        var version = await Version(repo.Name, auth, ct);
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
        return new(repo.Name, version.Branch, version.Commit, version.Tree, sources.ToArray());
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

    public async Task<string> OpenDraft(RepoSnapshot repo, Ticket ticket, string summary, IReadOnlyDictionary<string, string> changes,
        string jobId, CancellationToken ct)
    {
        var auth = await Authenticate(ct);
        var prefix = $"repos/{repo.Name}";
        var head = await Version(repo.Name, auth, ct);
        if (head.Commit != repo.Commit || head.Branch != repo.Branch)
            throw new IntegrationException("The base branch changed during this job. Request the fix again.");

        var tree = await Call(HttpMethod.Post, $"{prefix}/git/trees", auth, new
        {
            base_tree = repo.Tree,
            tree = changes.Select(file => new { path = file.Key, mode = "100644", type = "blob", content = file.Value }).ToArray()
        }, ct);
        var commit = await Call(HttpMethod.Post, $"{prefix}/git/commits", auth, new
        {
            message = $"fix: proposed fix for {ticket.Key}",
            tree = tree.GetProperty("sha").GetString(),
            parents = new[] { repo.Commit }
        }, ct);
        var branch = $"saadi/{ticket.Key.ToLowerInvariant()}-{jobId}";
        await Call(HttpMethod.Post, $"{prefix}/git/refs", auth, new { @ref = $"refs/heads/{branch}", sha = commit.GetProperty("sha").GetString() }, ct);
        try
        {
            var pr = await Call(HttpMethod.Post, $"{prefix}/pulls", auth, new
            {
                title = $"[{ticket.Key}] {Data.Clip(ticket.Title.ReplaceLineEndings(" "), 130)}",
                head = branch,
                @base = repo.Branch,
                draft = true,
                body = $"Ticket: {ticket.Url}\n\nProposed change:\n\n{Quote(summary)}\n\nVerification: Check the pull request's CI and review the diff before merging. Saadi did not execute the project tests."
            }, ct);
            return pr.GetProperty("html_url").GetString()!;
        }
        catch (IntegrationException)
        {
            throw new IntegrationException($"The branch {branch} was created, but GitHub did not confirm the draft pull request. Check the repository before retrying.");
        }
    }

    private async Task<(string Branch, string Commit, string Tree)> Version(string repo, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        var metadata = await Call(HttpMethod.Get, $"repos/{repo}", auth, null, ct);
        var branch = metadata.GetProperty("default_branch").GetString()!;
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
    private static string Quote(string value) => string.Join('\n', value.ReplaceLineEndings("\n").Split('\n').Select(line => $"> {line}"));
}
