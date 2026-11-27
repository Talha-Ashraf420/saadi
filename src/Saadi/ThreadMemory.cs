namespace Saadi;

internal sealed class ThreadMemory(string? path)
{
    private sealed record Turn(string Id, string User, DateTimeOffset Created, string Question, string Answer,
        LocalEvidence[] Evidence, string? OldReplyTimestamp)
    {
        internal static Turn From(LocalTask task) =>
            new(task.Id, task.User, task.Created, Data.Clip(task.Topic, 600), Data.Clip(task.Summary, 800),
                (task.Evidence ?? []).Take(3).ToArray(),
                task.Conversation is { Thread: null } ? task.Publication?.Timestamp : null);

        internal ConversationTurn For(string requester) => new(Question, Details, User == requester ? "you" : "teammate");

        internal string Details => Evidence.Length == 0 ? Answer
            : $"{Answer}\nFiles: {string.Join(", ", Evidence.Select(item => $"{item.Path}:{item.Line}"))}";
    }

    private sealed record Thread(string Key, string Project, Turn[] Turns);

    private const int MaxThreads = 256;
    private const int RecentTurns = 6;
    private Dictionary<(string Key, string Project), Thread>? threads;

    // LocalTaskStore holds its state lock when it calls this class.
    private Dictionary<(string Key, string Project), Thread> Load() =>
        threads ??= (path is null ? [] : StateFile.Read<Thread>(path)).ToDictionary(thread => (thread.Key, thread.Project));

    internal void Archive(LocalTask task)
    {
        if (task is not { Action: "chat", State: "completed", Topic: not null, Summary: not null, Conversation: { } room })
            return;
        var existing = Load();
        var key = (room.Key, task.Project);
        var history = existing.GetValueOrDefault(key)?.Turns ?? [];
        if (history.Any(turn => turn.Id == task.Id)) return;

        // Save before eviction. A restart between writes can leave two copies, which For removes by ID.
        var sorted = history.Append(Turn.From(task)).OrderBy(turn => turn.Created).ToArray();
        var older = sorted.Skip(1).Take(Math.Max(0, sorted.Length - 29));
        var kept = sorted.Take(1).Concat(older.Where(turn => turn.Evidence.Length > 0).TakeLast(3))
            .Concat(sorted.TakeLast(28)).DistinctBy(turn => turn.Id).ToArray();
        var updated = new Dictionary<(string Key, string Project), Thread>(existing)
        {
            [key] = new(room.Key, task.Project, kept)
        };
        if (updated.Count > MaxThreads)
        {
            var oldest = updated.Values.MinBy(thread => thread.Turns[^1].Created)!;
            updated.Remove((oldest.Key, oldest.Project));
        }
        if (path is not null) StateFile.Write(path, updated.Values);
        threads = updated;
    }

    internal string? ProjectFor(string key) => Load().Values.Where(thread => thread.Key == key)
        .MaxBy(thread => thread.Turns[^1].Created)?.Project;

    internal string? LegacyDirectMessageKey(string team, string channel, string user, string parent)
    {
        var prefix = $"{team}:{channel}:dm:{user}:";
        return Load().Values.FirstOrDefault(item => item.Key.StartsWith(prefix, StringComparison.Ordinal) &&
            item.Turns.Any(turn => turn.OldReplyTimestamp == parent))?.Key;
    }

    internal ConversationTurn[] For(LocalTask item, LocalTask[] previous)
    {
        if (item.Conversation is not { } room) return [];
        var archived = Load().GetValueOrDefault((room.Key, item.Project))?.Turns ?? [];
        var history = archived.Where(turn => turn.Created < item.Created).Concat(previous.Select(Turn.From))
            .DistinctBy(turn => turn.Id).OrderBy(turn => turn.Created).ToArray();
        var older = history.Take(Math.Max(0, history.Length - RecentTurns)).ToArray();
        var terms = FeedbackStore.Terms(item.Prompt);
        var relevant = older.Select(turn => (Turn: turn, Score: FeedbackStore.Terms($"{turn.Question} {turn.Details}").Count(terms.Contains)))
            .Where(match => match.Score > 0).OrderByDescending(match => match.Score).ThenByDescending(match => match.Turn.Created)
            .Take(3).Select(match => match.Turn);
        return older.Take(1).Concat(older.Where(turn => turn.Evidence.Length > 0).TakeLast(1)).Concat(relevant)
            .Concat(history.TakeLast(RecentTurns)).DistinctBy(turn => turn.Id).OrderBy(turn => turn.Created)
            .Select(turn => turn.For(item.User)).ToArray();
    }
}
