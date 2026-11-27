using System.Text.RegularExpressions;

namespace Saadi;

public sealed class LocalProjectSettings
{
    public string Name { get; init; } = "";
    public string[] SlackChannelIds { get; init; } = [];
    public string WorkerToken { get; init; } = "";
    public string[] SlackUserIds { get; init; } = [];
    public bool AllowPatches { get; init; }
}

public sealed record SlackConversation(string Key, string Channel, string? Thread)
{
    internal static SlackConversation InThread(string team, string channel, string user, string parent) =>
        new(channel.StartsWith('D') ? $"{team}:{channel}:dm:{user}:{parent}" : $"{team}:{channel}:thread:{parent}",
            channel, parent);

    internal static string? Parent(LocalTask task)
    {
        if (task.Conversation is not { } conversation) return null;
        if (conversation.Thread is not null) return conversation.Thread;
        var prefix = $"message:{conversation.Channel}:";
        if (!task.Trigger.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var parent = task.Trigger[prefix.Length..];
        return LocalTaskRules.ValidTimestamp(parent) ? parent : null;
    }

    internal static LocalTask Migrate(LocalTask task)
    {
        if (task.Conversation is not { } conversation || Parent(task) is not { } parent) return task;
        var team = conversation.Key.Split(':', 2)[0];
        if (!conversation.Key.StartsWith($"{team}:{conversation.Channel}:{task.User}:", StringComparison.Ordinal))
            return task;
        var scope = InThread(team, conversation.Channel, task.User, parent);
        return task with { Conversation = conversation with { Key = scope.Key } };
    }
}
public sealed record ConversationTurn(string User, string Assistant, string Speaker = "you");
public sealed record LocalTaskAssignment(string Id, string Lease, string Action, string Prompt, FeedbackLesson[]? PriorFeedback = null,
    ConversationTurn[]? ConversationHistory = null, bool AllowPatches = false, bool CanGiveFeedback = false);
public sealed record LocalEvidence(string Path, int Line);
public sealed record LocalCompletion(string Id, string Lease, string Summary, LocalEvidence[]? Evidence,
    bool Failed = false, bool PatchPrepared = false, string? Mode = null, FeedbackSubmission? Feedback = null);
public sealed record SlackPublication(string? Published = null, string? Timestamp = null, int Attempts = 0,
    DateTimeOffset? RetryAt = null, string? AttemptedStage = null, string? Failed = null);
public sealed record LocalTask(string Id, string Project, string Action, string Prompt, string User, string Trigger,
    DateTimeOffset Created, string State = "queued", string? Lease = null, DateTimeOffset? LeaseEnd = null,
    int Attempts = 0, string? Summary = null, LocalEvidence[]? Evidence = null, bool PatchPrepared = false,
    string? Topic = null, SlackConversation? Conversation = null, string? FeedbackAnchor = null,
    SlackPublication? Publication = null)
{
    internal string SlackStage => State switch { "queued" => "waiting", "running" => "working", _ => "result" };
}

public sealed class LocalTaskStore(Settings settings)
{
    private readonly object gate = new();
    private readonly string? path = settings.Demo || settings.LocalProjects.Count == 0
        ? null : $"{Path.GetFullPath(settings.JobStorePath)}.local.json";
    private readonly ThreadMemory memory = new(settings.Demo || settings.LocalProjects.Count == 0
        ? null : $"{Path.GetFullPath(settings.JobStorePath)}.local-threads.json");
    private Dictionary<string, LocalTask>? tasks;

    public LocalTask? Submit(string project, string action, string prompt, string user, string trigger,
        SlackConversation? conversation = null, string? immediateReply = null)
    {
        lock (gate)
        {
            var existing = Load();
            var duplicate = existing.Values.FirstOrDefault(task => task.User == user && task.Trigger == trigger);
            if (duplicate is not null) return duplicate;

            var now = DateTimeOffset.UtcNow;
            var updated = Fresh(existing, now);
            if (immediateReply is null &&
                updated.Values.Count(task => task.Project == project && task.State is "queued" or "running") >= 24)
                return null;
            if (updated.Count >= 256)
            {
                var oldest = updated.Values.Where(task => task.SlackStage == "result" &&
                    (task.Publication is null || task.Publication.Published == "result" || task.Publication.Failed == "result"))
                    .MinBy(task => task.Created);
                if (oldest is null) return null;
                memory.Archive(oldest);
                updated.Remove(oldest.Id);
            }
            var item = new LocalTask(Guid.NewGuid().ToString("N"), project, action, prompt, user, trigger, now,
                State: immediateReply is null ? "queued" : "completed", Summary: immediateReply, Conversation: conversation,
                Publication: conversation is null ? null : new());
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

    internal (LocalTask? Task, bool Ignored) SubmitConversation(SlackConversation conversation, string user,
        string trigger, string prompt, KeyValuePair<string, LocalProjectSettings>[] allowed, string[] named)
    {
        lock (gate)
        {
            var existing = Load();
            if (conversation.Channel.StartsWith('D'))
            {
                var legacy = existing.Values.FirstOrDefault(task => task.User == user &&
                    task.Conversation is { Thread: null } old && old.Channel == conversation.Channel &&
                    old.Key.StartsWith($"{settings.Slack.TeamId}:", StringComparison.Ordinal) &&
                    task.Publication?.Timestamp == conversation.Thread);
                var olderKey = legacy?.Conversation?.Key ??
                    memory.LegacyDirectMessageKey(settings.Slack.TeamId, conversation.Channel, user, conversation.Thread!);
                if (olderKey is not null) conversation = conversation with { Key = olderKey };
            }
            var active = existing.Values.Where(task => task.Action == "chat" && task.Conversation?.Key == conversation.Key)
                .MaxBy(task => task.Created)?.Project ?? memory.ProjectFor(conversation.Key);
            if (active is not null && !allowed.Any(pair => pair.Key == active)) return (null, true);

            var project = active ?? (named.Length == 1 ? named[0] : named.Length == 0 && allowed.Length == 1 ? allowed[0].Key : null);
            if (active is not null && named.Length == 1 && named[0] != active)
                return (Submit(active, "clarify", "", user, trigger, conversation,
                    "Start a new Slack thread to ask about the other project."), false);
            if (project is not null) return (Submit(project, "chat", prompt, user, trigger, conversation), false);

            var names = allowed.Select(pair => string.IsNullOrWhiteSpace(pair.Value.Name) ? pair.Key : pair.Value.Name);
            return (Submit(allowed[0].Key, "clarify", "", user, trigger, conversation,
                $"Which project should I look at? Include its name in your question. I can help with {string.Join(", ", names)}."), false);
        }
    }

    internal FeedbackSubject? FindFeedbackSubject(string id)
    {
        lock (gate)
        {
            var item = Load().GetValueOrDefault(id);
            return item is { Action: "task" or "chat", State: "completed", Summary: { } summary }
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
            var busy = updated.Values.Where(task => task.State == "running" && task.Conversation is not null)
                .Select(task => task.Conversation!.Key).ToHashSet(StringComparer.Ordinal);
            var item = updated.Values.Where(task => task.Project == project && task.State == "queued" && CanPublish(task) &&
                (task.Conversation is null || !busy.Contains(task.Conversation.Key))).MinBy(task => task.Created);
            if (item is null)
            {
                if (updated.Values.Any(task => task != existing[task.Id])) Save(updated);
                return null;
            }
            var lease = Guid.NewGuid().ToString("N");
            var previous = item.Conversation is null ? [] : updated.Values
                .Where(task => task.Project == item.Project && task.Action == "chat" && task.State == "completed" &&
                    task.Created < item.Created &&
                    task.Conversation?.Key == item.Conversation.Key && task.Topic is not null && task.Summary is not null)
                .ToArray();
            var anchor = previous.Where(task => task.User == item.User && task.Evidence is { Length: > 0 })
                .MaxBy(task => task.Created)?.Id;
            updated[item.Id] = item with
            {
                State = "running", Lease = lease, LeaseEnd = now.AddMinutes(5), Attempts = item.Attempts + 1,
                FeedbackAnchor = anchor
            };
            Save(updated);
            var history = memory.For(item, previous);
            return new(item.Id, lease, item.Action, item.Prompt, ConversationHistory: history,
                AllowPatches: settings.LocalProjects[project].AllowPatches, CanGiveFeedback: anchor is not null);
        }
    }

    public (LocalTask Task, bool NewResult)? Complete(string project, LocalCompletion result, FeedbackStore feedback)
    {
        lock (gate)
        {
            var existing = Load();
            var item = existing.GetValueOrDefault(result.Id);
            if (item is null || item.Project != project || item.Lease != result.Lease)
                return null;
            if (item.State is "completed" or "failed") return (item, false);
            if (item.State != "running" || item.LeaseEnd <= DateTimeOffset.UtcNow || !CanPublish(item) ||
                result.PatchPrepared && (item.Action is not ("local-fix" or "chat") || !settings.LocalProjects[project].AllowPatches))
                return null;
            var summary = result.Summary.Trim();
            if (result.Feedback is { } note)
            {
                if (item.Action != "chat" || !settings.LocalProjects[project].SlackUserIds.Contains(item.User, StringComparer.Ordinal))
                    return null;
                var anchor = item.FeedbackAnchor is not null ? FindFeedbackSubject(item.FeedbackAnchor) : null;
                if (anchor is not null && FeedbackStore.TryNormalize(anchor.Reference, note.Verdict, note.Reason, out _, out var submission))
                {
                    feedback.Record(anchor, anchor.Owner, submission);
                    summary = submission.Verdict == "confirmed"
                        ? "Thanks. I marked that finding as confirmed and will keep your explanation in mind."
                        : "Thanks. I marked that finding as a false alarm and will keep your explanation in mind.";
                }
                else summary = "I need a recent finding and a short reason before I can save that feedback.";
            }
            var completed = item with
            {
                State = result.Failed ? "failed" : "completed",
                Topic = Data.Clip(item.Prompt, item.Conversation is null ? 180 : 750),
                Prompt = "",
                Summary = summary,
                Evidence = result.Evidence ?? [],
                PatchPrepared = result.PatchPrepared,
                Publication = item.Publication ?? new()
            };
            Save(new(existing, StringComparer.Ordinal) { [item.Id] = completed });
            return (completed, true);
        }
    }

    internal LocalTask? NextSlackPublication(DateTimeOffset now)
    {
        if (path is null) return null;
        lock (gate)
        {
            var existing = Load();
            var refreshed = existing.Values.Select(task => Refresh(task, now)).Where(task => task != existing[task.Id]).ToArray();
            if (refreshed.Length > 0)
            {
                var updated = new Dictionary<string, LocalTask>(existing, StringComparer.Ordinal);
                foreach (var task in refreshed) updated[task.Id] = task;
                Save(updated);
            }
            return Load().Values.Where(task => task.Publication is { } publication &&
                publication.Published != task.SlackStage && publication.Failed != task.SlackStage &&
                (task.SlackStage == "result" || task.Created.AddSeconds(settings.Slack.ProgressDelaySeconds) <= now) &&
                (publication.RetryAt is null || publication.RetryAt <= now)).MinBy(task => task.Created);
        }
    }

    internal void RecordSlackPublication(string id, SlackPublication publication)
    {
        lock (gate)
        {
            var existing = Load();
            var task = existing[id];
            Save(new(existing, StringComparer.Ordinal) { [id] = task with { Publication = publication } });
        }
    }

    internal bool CanPublish(LocalTask task) => settings.LocalProjects.TryGetValue(task.Project, out var project) &&
        project.SlackUserIds.Contains(task.User, StringComparer.Ordinal) &&
        (task.Conversation is not { } conversation ||
            conversation.Key.StartsWith($"{settings.Slack.TeamId}:", StringComparison.Ordinal) &&
            (conversation.Channel.StartsWith('D') || project.SlackChannelIds.Contains(conversation.Channel, StringComparer.Ordinal)));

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

    public static string RenderConversation(LocalTask task)
    {
        var details = string.Join('\n', (task.Evidence ?? []).Select(item => $"• {item.Path}:{item.Line}"));
        var patch = task.PatchPrepared
            ? $"\n\nI saved a patch on your laptop as {task.Id}.patch. You can review and apply it there." : "";
        return $"{task.Summary}{(details.Length == 0 ? "" : $"\n\nFiles I looked at\n{details}")}{patch}";
    }

    private Dictionary<string, LocalTask> Load() => tasks ??= (path is null ? [] : StateFile.Read<LocalTask>(path))
        .Select(SlackConversation.Migrate)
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
                Summary = "The laptop did not finish this task before it expired. Check that the worker is running and submit the task again.",
                Publication = item.Publication ?? new() };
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
    public static bool ValidPrompt(string value) => value.Length is >= 1 and <= 4000 &&
        !value.Any(c => char.IsControl(c) && c != '\n' && c != '\t');
    public static bool ValidChannel(string value) => ChannelPattern().IsMatch(value);
    public static bool ValidTimestamp(string value) => TimestampPattern().IsMatch(value);
    public static bool ValidResult(LocalCompletion result) =>
        ValidId(result.Id) && ValidId(result.Lease) && result.Summary?.Trim().Length is >= 1 and <= 1800 &&
        !result.Summary.Any(c => char.IsControl(c) && c != '\n') &&
        (!result.Failed || !result.PatchPrepared && result.Feedback is null) &&
        (result.Mode is null or "reply" or "project" or "patch" or "feedback") &&
        (result.Feedback is null || result.Mode == "feedback" && !result.PatchPrepared &&
            FeedbackStore.TryNormalize(result.Id, result.Feedback.Verdict, result.Feedback.Reason, out _, out _)) &&
        (result.Evidence is null || result.Evidence.Length <= 8 &&
            result.Evidence.All(item => item?.Path is not null && Paths.Context(item.Path) && item.Line is >= 1 and <= 100000));

    [GeneratedRegex("^[A-Z][A-Z0-9]{1,14}$")]
    private static partial Regex ProjectPattern();

    [GeneratedRegex("^[CDG][A-Z0-9]{2,}$")]
    private static partial Regex ChannelPattern();

    [GeneratedRegex(@"^\d{1,18}\.\d{1,8}$")]
    private static partial Regex TimestampPattern();

    [GeneratedRegex("^[UW][A-Z0-9]{2,}$")]
    private static partial Regex UserPattern();
}
