using System.Text.Json;
using System.Text.RegularExpressions;

namespace Saadi;

public sealed class Settings
{
    public bool Demo { get; init; }
    public string ApiKey { get; init; } = "";
    public JiraSettings Jira { get; init; } = new();
    public SlackSettings Slack { get; init; } = new();
    public GitHubSettings GitHub { get; init; } = new();
    public ModelSettings Model { get; init; } = new();
    public Dictionary<string, ProjectSettings> Projects { get; init; } = [];

    public ProjectSettings? Project(string ticket) =>
        Projects.FirstOrDefault(x => x.Key.Equals(ticket.Split('-')[0], StringComparison.OrdinalIgnoreCase)).Value;

    public void Validate()
    {
        if (Demo) return;
        if (ApiKey.Length is > 0 and < 24) throw new InvalidOperationException("Use an API key of at least 24 characters.");
        if (ApiKey.Length == 0 && Slack.SigningSecret.Length == 0)
            throw new InvalidOperationException("Configure an API key or a Slack app before starting live mode.");
        if (Slack.SigningSecret.Length != 0 && (Slack.TeamId.Length == 0 || Slack.BotToken.Length == 0))
            throw new InvalidOperationException("Slack requires a workspace ID and bot token.");
        if (Projects.Count == 0) throw new InvalidOperationException("Configure at least one project.");
        if (Jira.Token.Length == 0 || Model.Name.Length == 0 ||
            !ValidEndpoint(Jira.BaseUrl) || (Jira.BrowseBaseUrl.Length > 0 && !ValidEndpoint(Jira.BrowseBaseUrl)) ||
            !ValidEndpoint(Model.Endpoint))
            throw new InvalidOperationException("Configure the Jira credentials and model endpoint and name.");
        if (!ValidEndpoint(GitHub.ApiBase) || !ValidEndpoint(Slack.ApiBase) ||
            !(GitHub.Token.Length > 0 || (GitHub.AppId > 0 && GitHub.InstallationId > 0 && GitHub.PrivateKey.Length > 0)))
            throw new InvalidOperationException("Configure GitHub app credentials or a pilot token.");
        foreach (var (key, project) in Projects)
        {
            if (!Regex.IsMatch(key, "^[A-Z][A-Z0-9]{1,14}$") || project.Repositories.Length is < 1 or > 3)
                throw new InvalidOperationException("Each project needs a valid Jira key and one to three repositories.");
            if (project.Repositories.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != project.Repositories.Length)
                throw new InvalidOperationException("Repository mappings must be unique in a project.");
            foreach (var repo in project.Repositories)
                if (!ValidRepo(repo.Name) || repo.FocusPaths.Length > 12 || repo.FocusPaths.Any(p => !Paths.Context(p)))
                    throw new InvalidOperationException("Invalid repository or focus path.");
            if (project.Wiki is { } wiki && (!ValidRepo(wiki.Repository) || !Paths.Context(wiki.Path)))
                throw new InvalidOperationException("Invalid wiki repository or path.");
            if (project.AzureLogs is { } logs && (logs.WorkspaceId == Guid.Empty || !Regex.IsMatch(logs.AppRole, @"^[A-Za-z0-9_. -]{1,100}$")))
                throw new InvalidOperationException("Invalid Azure workspace ID or application role.");
            if (project.SlackUserIds.Concat(project.SlackFixUserIds).Any(id => !Regex.IsMatch(id, "^[UW][A-Z0-9]{2,}$")))
                throw new InvalidOperationException("Enter Slack user IDs to grant access.");
        }
    }

    private static bool ValidRepo(string value) => Regex.IsMatch(value, @"^[A-Za-z0-9_-]+/[A-Za-z0-9_.-]+$");
    private static bool ValidEndpoint(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.UserInfo.Length == 0 && (uri.Scheme == "https" || (uri.IsLoopback && uri.Scheme == "http"));
}

public sealed class JiraSettings
{
    public string BaseUrl { get; init; } = "";
    public string BrowseBaseUrl { get; init; } = "";
    public string Email { get; init; } = "";
    public string Token { get; init; } = "";
}
public sealed class SlackSettings
{
    public string ApiBase { get; init; } = "https://slack.com/api";
    public string TeamId { get; init; } = "";
    public string SigningSecret { get; init; } = "";
    public string BotToken { get; init; } = "";
}
public sealed class GitHubSettings
{
    public string ApiBase { get; init; } = "https://api.github.com";
    public long AppId { get; init; }
    public long InstallationId { get; init; }
    public string PrivateKey { get; init; } = "";
    public string Token { get; init; } = "";
}
public sealed class ModelSettings
{
    public string Endpoint { get; init; } = "";
    public string Name { get; init; } = "";
    public string ApiKey { get; init; } = "";
    public string ApiKeyHeader { get; init; } = "Authorization";
}
public sealed class ProjectSettings
{
    public string Name { get; init; } = "";
    public RepoSettings[] Repositories { get; init; } = [];
    public WikiSettings? Wiki { get; init; }
    public string[] SlackChannels { get; init; } = [];
    public string[] SlackUserIds { get; init; } = [];
    public string[] SlackFixUserIds { get; init; } = [];
    public bool AllowFix { get; init; }
    public AzureLogsSettings? AzureLogs { get; init; }
}
public sealed class AzureLogsSettings
{
    public Guid WorkspaceId { get; init; }
    public string AppRole { get; init; } = "";
}
public sealed class RepoSettings
{
    public string Name { get; init; } = "";
    public string[] FocusPaths { get; init; } = [];
}
public sealed class WikiSettings
{
    public string Repository { get; init; } = "";
    public string Path { get; init; } = "";
}

public sealed record Ticket(string Key, string Title, string Description, string Url, string[] Comments);
public sealed record Source(string Repository, string Commit, string Path, string Content)
{
    public string Url => $"https://github.com/{Repository}/blob/{Commit}/{Paths.Encode(Path)}";
}
public sealed record RepoSnapshot(string Name, string Branch, string Commit, string Tree, Source[] Files);
public sealed record ProjectContext(Ticket Ticket, string ProjectName, RepoSnapshot[] Repositories, Source? Wiki, string[] SlackNotes, string[] AzureNotes, string[] Warnings);
public sealed record Citation(string Repository, string Path, int Line);
public sealed record Finding(string Cause, string Impact, string NextStep, Citation[] Citations);
public sealed record Edit(string Path, string Before, string After);
public sealed record FixProposal(string Repository, string Summary, bool Ready, Edit[] Edits);
public sealed record InvestigationResult(string Summary, string Impact, string NextStep, string[] Evidence, bool Reproduced, string[] Warnings);
public sealed record FixResult(string Summary, string? PullRequestUrl, string Verification);
public sealed record Submission(string Ticket, string Action);
public sealed record SlackDelivery(string User, string Key);
public sealed record JobRequest(string Id, string Ticket, string Action, string Owner, SlackDelivery? Delivery);
public sealed record JobResult(string Id, string Ticket, string Action, string Status,
    InvestigationResult? Investigation = null, FixResult? Fix = null, string? Error = null);

internal static class Paths
{
    private static readonly string[] ContextExtensions = [".cs", ".csproj", ".sln", ".slnx", ".ts", ".html", ".scss", ".css", ".md"];
    private static readonly string[] EditExtensions = [".cs", ".ts", ".html", ".scss", ".css"];
    public static bool Context(string path) =>
        path.Length is > 0 and <= 240 && path.Split('/').All(segment => segment.Length > 0
            && !segment.StartsWith('.') && segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ' '))
        && ContextExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
        && !path.Split('/').Any(part => part is "bin" or "obj" or "dist" or "node_modules" or "vendor")
        && !Regex.IsMatch(path, @"(^|/)(secrets?|credentials?)([./]|$)", RegexOptions.IgnoreCase);

    public static bool Editable(string path) =>
        Context(path) && EditExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
        && !Regex.IsMatch(path, @"(^|/)(Program\.cs|Startup\.cs|ngsw-config[^/]*|[^/]*\.generated\.[^.]+)$", RegexOptions.IgnoreCase);

    public static string Encode(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
}

internal static class Data
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string Clip(string? value, int limit) =>
        value is null ? "" : value.Length <= limit ? value : value[..limit];
}
