using System.Text.RegularExpressions;

namespace Saadi;

public sealed class LocalProjectSettings
{
    public string WorkerToken { get; init; } = "";
    public string[] SlackUserIds { get; init; } = [];
    public bool AllowPatches { get; init; }
}

public sealed record LocalTaskAssignment(string Id, string Lease, string Action, string Prompt, FeedbackLesson[]? PriorFeedback = null);
public sealed record LocalEvidence(string Path, int Line);
public sealed record LocalCompletion(string Id, string Lease, string Summary, LocalEvidence[]? Evidence,
    bool Failed = false, bool PatchPrepared = false);
public sealed record LocalTask(string Id, string Project, string Action, string Prompt, string User, string Trigger,
    DateTimeOffset Created, string State = "queued", string? Lease = null, DateTimeOffset? LeaseEnd = null,
    int Attempts = 0, string? Summary = null, LocalEvidence[]? Evidence = null, bool PatchPrepared = false,
    string? Topic = null);

public sealed class LocalTaskStore(Settings settings)
{
    private readonly object gate = new();
    private readonly string? path = settings.Demo || settings.LocalProjects.Count == 0
        ? null : $"{Path.GetFullPath(settings.JobStorePath)}.local.json";
    private Dictionary<string, LocalTask>? tasks;

    public LocalTask? Submit(string project, string action, string prompt, string user, string trigger)
    {
        lock (gate)
        {
            var existing = Load();
            var duplicate = existing.Values.FirstOrDefault(task => task.User == user && task.Trigger == trigger);
            if (duplicate is not null) return duplicate;

            var now = DateTimeOffset.UtcNow;
            var updated = Fresh(existing, now);
            if (updated.Values.Count(task => task.Project == project && task.State is "queued" or "running") >= 24)
                return null;
            if (updated.Count >= 256)
            {
                var oldest = updated.Values.Where(task => task.State is "completed" or "failed").MinBy(task => task.Created);
                if (oldest is null) return null;
                updated.Remove(oldest.Id);
            }
            var item = new LocalTask(Guid.NewGuid().ToString("N"), project, action, prompt, user, trigger, now);
            updated[item.Id] = item;
            Save(updated);
            return item;
        }
    }

    public LocalTask? Get(string id, string user)
    {
        lock (gate)
        {
            var task = Load().GetValueOrDefault(id);
            if (task?.User != user) return null;
            return Refresh(task, DateTimeOffset.UtcNow);
        }
    }

    internal FeedbackSubject? FindFeedbackSubject(string id)
    {
        lock (gate)
        {
            var item = Load().GetValueOrDefault(id);
            return item is { Action: "task", State: "completed", Summary: { } summary }
                ? new(id, item.Project, $"slack:{settings.Slack.TeamId}:{item.User}", Data.Clip(summary, 700),
                    ContextTitle: item.Topic, Local: true)
                : null;
        }
    }

    public LocalTaskAssignment? Claim(string project)
    {
        lock (gate)
        {
            var existing = Load();
            var now = DateTimeOffset.UtcNow;
            var updated = Fresh(existing, now);
            var item = updated.Values.Where(task => task.Project == project && task.State == "queued").MinBy(task => task.Created);
            if (item is null)
            {
                if (updated.Values.Any(task => task != existing[task.Id])) Save(updated);
                return null;
            }
            var lease = Guid.NewGuid().ToString("N");
            updated[item.Id] = item with
            {
                State = "running", Lease = lease, LeaseEnd = now.AddMinutes(5), Attempts = item.Attempts + 1
            };
            Save(updated);
            return new(item.Id, lease, item.Action, item.Prompt);
        }
    }

    public (LocalTask Task, bool NewResult)? Complete(string project, LocalCompletion result)
    {
        lock (gate)
        {
            var existing = Load();
            var item = existing.GetValueOrDefault(result.Id);
            if (item is null || item.Project != project || item.Lease != result.Lease)
                return null;
            if (item.State is "completed" or "failed") return (item, false);
            if (item.State != "running" || item.LeaseEnd <= DateTimeOffset.UtcNow ||
                result.PatchPrepared && (item.Action != "local-fix" || !settings.LocalProjects[project].AllowPatches))
                return null;
            var completed = item with
            {
                State = result.Failed ? "failed" : "completed",
                Topic = Data.Clip(item.Prompt, 180),
                Prompt = "",
                Summary = result.Summary.Trim(),
                Evidence = result.Evidence ?? [],
                PatchPrepared = result.PatchPrepared
            };
            Save(new(existing, StringComparer.Ordinal) { [item.Id] = completed });
            return (completed, true);
        }
    }

    public static string Render(LocalTask task)
    {
        var title = $"{task.Project} · {task.State} · {task.Id}";
        if (task.State == "queued") return $"{title}\nWaiting for the project worker on the laptop.";
        if (task.State == "running") return $"{title}\nThe laptop worker is investigating.";
        var evidence = (task.Evidence ?? []).Select(item => $"{item.Path}:{item.Line}");
        var patch = task.PatchPrepared ? $"\n\nPatch saved on the laptop as {task.Id}.patch. Review and apply it locally." : "";
        var feedback = task is { Action: "task", State: "completed" }
            ? $"\n\nRecord feedback with /bug feedback {task.Id} confirmed|false-alarm REASON." : "";
        return $"{title}\n\n{task.Summary}\n{string.Join('\n', evidence)}{patch}{feedback}".TrimEnd();
    }

    private Dictionary<string, LocalTask> Load() => tasks ??= (path is null ? [] : StateFile.Read<LocalTask>(path))
        .ToDictionary(item => item.Id, StringComparer.Ordinal);

    private void Save(Dictionary<string, LocalTask> updated)
    {
        if (path is not null) StateFile.Write(path, updated.Values);
        tasks = updated;
    }

    private static Dictionary<string, LocalTask> Fresh(Dictionary<string, LocalTask> original, DateTimeOffset now) =>
        original.Values.Select(task => Refresh(task, now)).ToDictionary(task => task.Id, StringComparer.Ordinal);

    private static LocalTask Refresh(LocalTask item, DateTimeOffset now)
    {
        if (item.State is "completed" or "failed") return item;
        if (item.Created.AddDays(1) <= now || (item.State == "running" && item.LeaseEnd <= now && item.Attempts >= 3))
            return item with { State = "failed", Lease = null, LeaseEnd = null, Prompt = "",
                Summary = "The laptop did not finish this task before it expired. Check that the worker is running and submit the task again." };
        return item.State == "running" && item.LeaseEnd <= now
            ? item with { State = "queued", Lease = null, LeaseEnd = null }
            : item;
    }
}

internal static partial class LocalTaskRules
{
    public static bool ValidProject(string value) => ProjectPattern().IsMatch(value);
    public static bool ValidSlackUser(string value) => UserPattern().IsMatch(value);
    public static bool ValidSecret(string value) => value.Length is >= 32 and <= 128 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    public static bool ValidId(string? id) => id?.Length == 32 && id.All(c => char.IsAsciiHexDigitLower(c));
    public static bool ValidPrompt(string value) => value.Length is >= 3 and <= 1000 && !value.Any(char.IsControl);
    public static bool ValidResult(LocalCompletion result) =>
        ValidId(result.Id) && ValidId(result.Lease) && result.Summary?.Trim().Length is >= 1 and <= 1800 &&
        !result.Summary.Any(c => char.IsControl(c) && c != '\n') &&
        (!result.Failed || !result.PatchPrepared) && (result.Evidence is null || result.Evidence.Length <= 8 &&
            result.Evidence.All(item => item?.Path is not null && Paths.Context(item.Path) && item.Line is >= 1 and <= 100000));

    [GeneratedRegex("^[A-Z][A-Z0-9]{1,14}$")]
    private static partial Regex ProjectPattern();

    [GeneratedRegex("^[UW][A-Z0-9]{2,}$")]
    private static partial Regex UserPattern();
}
