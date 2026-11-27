using System.Text.Json;
using System.Text.RegularExpressions;

namespace Saadi;

public sealed class Settings
{
    public bool Demo { get; init; }
    public string ApiKey { get; init; } = "";
    public string JobStorePath { get; init; } = "data/jobs.json";
    public int CheckPollSeconds { get; init; } = 20;
    public int CheckTimeoutMinutes { get; init; } = 30;
    public JiraSettings Jira { get; init; } = new();
    public SlackSettings Slack { get; init; } = new();
    public GitHubSettings GitHub { get; init; } = new();
    public ModelSettings Model { get; init; } = new();
    public Dictionary<string, ProjectSettings> Projects { get; init; } = [];
    public Dictionary<string, LocalProjectSettings> LocalProjects { get; init; } = [];

    public ProjectSettings? Project(string ticket) =>
        Projects.FirstOrDefault(x => x.Key.Equals(ticket.Split('-')[0], StringComparison.OrdinalIgnoreCase)).Value;

    public KeyValuePair<string, ProjectSettings>? ProjectForRepo(string repository) =>
        Projects.Where(project => project.Value.Repositories.Any(repo => repo.Name.Equals(repository, StringComparison.OrdinalIgnoreCase)))
            .Select(project => (KeyValuePair<string, ProjectSettings>?)project).SingleOrDefault();

    public bool CanRun(string ticket, string action, string? slackUser)
    {
        if (Demo) return true;
        var project = Project(ticket);
        if (project is null) return false;
        var write = slackUser is null || project.SlackFixUserIds.Contains(slackUser);
        return action switch
        {
            "wiki" => project.AllowWikiDrafts && write,
            "fix" or "fix-review" => project.AllowFix && write,
            "investigate" => write || project.SlackUserIds.Contains(slackUser!),
            _ => false
        };
    }

    public bool CanGiveFeedback(string project, string? slackUser) =>
        Demo || Project(project) is { } mapped && (slackUser is null ||
            mapped.SlackFeedbackUserIds.Contains(slackUser) || mapped.SlackFixUserIds.Contains(slackUser));

    public void Validate()
    {
        if (CheckPollSeconds is < 1 or > 120 || CheckTimeoutMinutes is < 1 or > 120 || string.IsNullOrWhiteSpace(JobStorePath))
            throw new InvalidOperationException("Configure a jobs file and valid check polling and timeout values.");
        if (Demo) return;
        if (ApiKey.Length is > 0 and < 24) throw new InvalidOperationException("Use an API key of at least 24 characters.");
        if (ApiKey.Length == 0 && Slack.SigningSecret.Length == 0)
            throw new InvalidOperationException("Configure an API key or a Slack app before starting live mode.");
        if (Slack.SigningSecret.Length != 0 && (Slack.TeamId.Length == 0 || Slack.BotToken.Length == 0))
            throw new InvalidOperationException("Slack requires a workspace ID and bot token.");
        if (Projects.Count == 0 && LocalProjects.Count == 0)
            throw new InvalidOperationException("Configure at least one project.");
        if (Slack.BotUserId.Length > 0 && !LocalTaskRules.ValidSlackUser(Slack.BotUserId))
            throw new InvalidOperationException("Enter the Slack bot's member ID.");
        if (!ValidEndpoint(Slack.ApiBase))
            throw new InvalidOperationException("Configure a valid Slack API endpoint.");
        if (Slack.ProgressDelaySeconds is < 0 or > 120)
            throw new InvalidOperationException("Set the Slack progress delay to between 0 and 120 seconds.");
        if (LocalProjects.Count > 0)
        {
            if (Slack.SigningSecret.Length == 0)
                throw new InvalidOperationException("Local projects require a Slack app.");
            foreach (var (key, project) in LocalProjects)
            {
                if (!LocalTaskRules.ValidProject(key) || !LocalTaskRules.ValidSecret(project.WorkerToken) ||
                    project.SlackUserIds.Length == 0 || project.SlackUserIds.Any(id => !LocalTaskRules.ValidSlackUser(id)) ||
                    project.SlackChannelIds.Any(id => !LocalTaskRules.ValidChannel(id) || id.StartsWith('D')))
                    throw new InvalidOperationException("Each local project needs a project key, worker token and authorized Slack members.");
            }
            if (LocalProjects.Values.Select(project => project.WorkerToken).Distinct(StringComparer.Ordinal).Count() != LocalProjects.Count)
                throw new InvalidOperationException("Use a different worker token for each local project.");
        }
        if (Projects.Count == 0) return;
        if (Jira.Token.Length == 0 || Model.Name.Length == 0 ||
            !ValidEndpoint(Jira.BaseUrl) || (Jira.BrowseBaseUrl.Length > 0 && !ValidEndpoint(Jira.BrowseBaseUrl)) ||
            !ValidEndpoint(Model.Endpoint))
            throw new InvalidOperationException("Configure the Jira credentials and model endpoint and name.");
        if (!ValidEndpoint(GitHub.ApiBase) ||
            !(GitHub.Token.Length > 0 || (GitHub.AppId > 0 && GitHub.InstallationId > 0 && GitHub.PrivateKey.Length > 0)))
            throw new InvalidOperationException("Configure GitHub app credentials or a pilot token.");
        var repoNames = Projects.Values.SelectMany(project => project.Repositories).Select(repo => repo.Name).ToArray();
        if (repoNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != repoNames.Length)
            throw new InvalidOperationException("A code repository must map to one Jira project.");
        var wikiPages = Projects.Values.Where(project => project.Wiki is not null)
            .Select(project => $"{project.Wiki!.Repository}/{project.Wiki.Path}").ToArray();
        if (wikiPages.Distinct(StringComparer.OrdinalIgnoreCase).Count() != wikiPages.Length)
            throw new InvalidOperationException("Map a distinct wiki page for each project.");
        if (Projects.Values.Any(p => p.ReviewPullRequests || p.WikiOnMerge) && GitHub.WebhookSecret.Length < 24)
            throw new InvalidOperationException("Automatic GitHub jobs require a webhook secret of at least 24 characters.");
        foreach (var (key, project) in Projects)
        {
            if (!Regex.IsMatch(key, "^[A-Z][A-Z0-9]{1,14}$") || project.Repositories.Length is < 1 or > 3)
                throw new InvalidOperationException("Each project needs a valid Jira key and one to three repositories.");
            if (project.Repositories.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != project.Repositories.Length)
                throw new InvalidOperationException("Repository mappings must be unique in a project.");
            foreach (var repo in project.Repositories)
                if (!ValidRepo(repo.Name) || repo.FocusPaths.Length > 12 || repo.FocusPaths.Any(p => !Paths.Context(p)) ||
                    repo.RequiredChecks.Length > 20 || repo.RequiredChecks.Any(name => string.IsNullOrWhiteSpace(name) || name.Length > 150) ||
                    !Regex.IsMatch(repo.CheckApp, "^[a-z0-9-]{1,80}$"))
                    throw new InvalidOperationException("Invalid repository or focus path.");
            if (project.Wiki is { } wiki && (!ValidRepo(wiki.Repository) || !Paths.Context(wiki.Path) || !wiki.Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Invalid wiki repository or path.");
            if ((project.AllowWikiDrafts || project.WikiOnMerge) &&
                (project.Wiki is null || project.Repositories.Any(r => r.Name.Equals(project.Wiki.Repository, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException("Wiki drafts must target a separate documentation repository.");
            if (project.WikiOnMerge && !project.AllowWikiDrafts)
                throw new InvalidOperationException("Enable wiki drafts before enabling wiki updates on merge.");
            if (project.AzureLogs is { } logs && (logs.WorkspaceId == Guid.Empty || !Regex.IsMatch(logs.AppRole, @"^[A-Za-z0-9_. -]{1,100}$")))
                throw new InvalidOperationException("Invalid Azure workspace ID or application role.");
            if (project.SlackUserIds.Concat(project.SlackFixUserIds).Concat(project.SlackFeedbackUserIds).Any(id => !Regex.IsMatch(id, "^[UW][A-Z0-9]{2,}$")))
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
    public string BotUserId { get; init; } = "";
    public string SigningSecret { get; init; } = "";
    public string BotToken { get; init; } = "";
    public int ProgressDelaySeconds { get; init; } = 10;
}
public sealed class GitHubSettings
{
    public string ApiBase { get; init; } = "https://api.github.com";
    public string WebhookSecret { get; init; } = "";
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
    public string[] SlackFeedbackUserIds { get; init; } = [];
    public bool AllowFix { get; init; }
    public bool ReviewPullRequests { get; init; }
    public bool AllowWikiDrafts { get; init; }
    public bool WikiOnMerge { get; init; }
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
    public string[] RequiredChecks { get; init; } = [];
    public string CheckApp { get; init; } = "github-actions";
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
public sealed record RepoSnapshot(string Name, string Branch, string Commit, string Tree, Source[] Files, bool UseDefaultBranch = true);
public sealed record ProjectContext(Ticket Ticket, string ProjectName, RepoSnapshot[] Repositories, Source? Wiki, string[] SlackNotes, string[] AzureNotes, string[] Warnings, FeedbackLesson[]? PriorFeedback = null);
public sealed record Citation(string Repository, string Path, int Line);
public sealed record Finding(string Cause, string Impact, string NextStep, Citation[] Citations);
public sealed record Edit(string Path, string Before, string After);
public sealed record FixProposal(string Repository, string Summary, bool Ready, Edit[] Edits);
public sealed record InvestigationResult(string Summary, string Impact, string NextStep, string[] Evidence, bool Reproduced, string[] Warnings, string? TicketTitle = null);
public sealed record Verification(string State, string Message, CheckEvidence[] Checks);
public sealed record CheckEvidence(string Name, string State, string? Url);
public sealed record PublishedDraft(string Repository, int Number, string Head, string Url);
public sealed record FixResult(string Summary, string? PullRequestUrl, string Verification, PublishedDraft? Draft = null, Verification? CheckResult = null);
public sealed record PullTarget(string Repository, int Number, string Head, string BaseBranch);
public sealed record PullSnapshot(PullTarget Target, string Title, string Url, PullFile[] Files, bool Limited);
public sealed record PullFile(string Path, string Patch, int[] AddedLines);
public sealed record ReviewSuggestion(string Path, int Line, string Problem, string Impact, string Test);
public sealed record ReviewProposal(ReviewSuggestion[] Findings);
public sealed record ReviewConfirmation(int[] Confirmed);
public sealed record ReviewFinding(string Path, int Line, string Url, string Problem, string Impact, string Test);
public sealed record ReviewResult(string? PullRequestUrl, ReviewFinding[] Findings, string Message, bool Published);
public sealed record ReviewFixTarget(PullTarget Pull, ReviewFinding Finding);
public sealed record WikiProposal(bool Changed, string Summary, string Markdown);
public sealed record WikiResult(string Summary, string? PullRequestUrl);
public sealed record WikiSnapshot(RepoSnapshot Repo, Source? Page);
public sealed record WikiInput(string Project, string Key, RepoSnapshot[] Repositories, Source? Existing, PullSnapshot? MergedChange);

public sealed record Submission(string Ticket, string Action);
public sealed record SlackDelivery(string User, string Key);
public sealed record JobRequest(string Id, string Ticket, string Action, string Owner, SlackDelivery? Delivery, PullTarget? Pull = null, string? DedupKey = null, ReviewFixTarget? ReviewFix = null);
public sealed record JobResult(string Id, string Ticket, string Action, string Status,
    InvestigationResult? Investigation = null, FixResult? Fix = null, string? Error = null,
    ReviewResult? Review = null, WikiResult? Wiki = null);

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
    public static bool IsHead(string value) => Regex.IsMatch(value, "^[a-f0-9]{40}$", RegexOptions.IgnoreCase);
    public static string Clip(string? value, int limit) =>
        value is null ? "" : value.Length <= limit ? value : value[..limit];
}
