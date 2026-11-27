using System.Text.RegularExpressions;

namespace Saadi;

public sealed record FeedbackSubmission(string Verdict, string Reason);
public sealed record FeedbackStatus(string Reference, string Verdict, int Reviewers);
public sealed record FeedbackLesson(string Verdict, string Finding, string Reason, string? Path);
internal sealed record FeedbackSubject(string Reference, string Project, string Owner, string Finding,
    string? Ticket = null, string? Repository = null, string? Path = null, string? ContextTitle = null, bool Local = false);

public sealed partial class FeedbackStore
{
    private sealed record Vote(string Reviewer, string Verdict, string Reason, DateTimeOffset At);
    private sealed record Entry(FeedbackSubject Subject, Vote[] Votes);

    private const int MaxCases = 1000;
    private static readonly HashSet<string> CommonTerms = new(StringComparer.Ordinal)
    {
        "about", "after", "before", "could", "does", "doesn", "error", "from", "have", "into", "must",
        "only", "should", "that", "their", "there", "these", "this", "when", "where", "which", "with", "would"
    };

    private readonly object gate = new();
    private readonly string? path;
    private Dictionary<string, Entry> entries;

    public FeedbackStore(Settings settings)
    {
        // JobQueue holds the single writer lock for the directory's configured state.
        path = settings.Demo ? null : $"{Path.GetFullPath(settings.JobStorePath)}.feedback.json";
        entries = (path is null ? [] : StateFile.Read<Entry>(path))
            .ToDictionary(entry => entry.Subject.Reference, StringComparer.Ordinal);
    }

    public static bool TryNormalize(string? reference, string? verdict, string? reason, out string id, out FeedbackSubmission submission)
    {
        var validReference = TryReference(reference, out id);
        submission = new(verdict?.Trim().ToLowerInvariant() ?? "", reason?.Trim() ?? "");
        return validReference && submission.Verdict is "confirmed" or "false-alarm" &&
            submission.Reason.Length is >= 8 and <= 500 && !submission.Reason.Any(char.IsControl);
    }

    public static bool TryReference(string? reference, out string normalized)
    {
        normalized = reference?.Trim().ToLowerInvariant() ?? "";
        return ReferencePattern().IsMatch(normalized);
    }

    internal FeedbackSubject? Subject(string reference)
    {
        lock (gate) return entries.GetValueOrDefault(reference)?.Subject;
    }

    public FeedbackStatus Status(string reference)
    {
        lock (gate)
            return entries.TryGetValue(reference, out var entry) ? new(reference, Verdict(entry), entry.Votes.Length)
                : new(reference, "unrated", 0);
    }

    internal FeedbackStatus Record(FeedbackSubject subject, string reviewer, FeedbackSubmission submission)
    {
        lock (gate)
        {
            var previous = entries.GetValueOrDefault(subject.Reference)?.Votes ?? [];
            var existing = previous.SingleOrDefault(vote => vote.Reviewer == reviewer);
            if (existing?.Verdict == submission.Verdict && existing.Reason == submission.Reason)
                return new(subject.Reference, Verdict(entries[subject.Reference]), previous.Length);

            var votes = previous.Where(vote => vote.Reviewer != reviewer)
                .Append(new Vote(reviewer, submission.Verdict, submission.Reason, DateTimeOffset.UtcNow)).ToArray();
            var entry = new Entry(subject, votes);
            var state = new Dictionary<string, Entry>(entries, StringComparer.Ordinal) { [subject.Reference] = entry };
            if (state.Count > MaxCases)
            {
                var oldest = state.Values.MinBy(item => item.Votes.Max(vote => vote.At))!;
                state.Remove(oldest.Subject.Reference);
            }
            if (path is not null) StateFile.Write(path, state.Values);
            entries = state;
            return new(subject.Reference, Verdict(entry), votes.Length);
        }
    }

    public FeedbackLesson[] ForTicket(string project, Ticket ticket) =>
        Recall(project, null, ticket.Key, $"{ticket.Title} {ticket.Description}", []);

    public FeedbackLesson[] ForReview(string project, string repository, ReviewSuggestion[] candidates) =>
        Recall(project, repository, null, string.Join(' ', candidates.Select(item => item.Problem)),
            candidates.Select(item => item.Path).ToHashSet(StringComparer.Ordinal));

    public FeedbackLesson[] ForLocal(string project, string prompt) =>
        Recall(project, null, null, prompt, [], local: true);

    private FeedbackLesson[] Recall(string project, string? repository, string? ticket, string query, HashSet<string> paths, bool local = false)
    {
        var terms = Terms(query);
        lock (gate)
        {
            return entries.Values
                .Where(entry => entry.Subject.Project == project && entry.Subject.Local == local &&
                    string.Equals(entry.Subject.Repository, repository, StringComparison.OrdinalIgnoreCase))
                .Where(entry => Verdict(entry) != "conflicted")
                .Select(entry =>
                {
                    var vote = entry.Votes.MaxBy(item => item.At)!;
                    var overlap = Terms($"{entry.Subject.ContextTitle} {entry.Subject.Finding} {vote.Reason}").Count(terms.Contains);
                    var score = ticket is not null && entry.Subject.Ticket == ticket ? 100
                        : entry.Subject.Path is { } file && paths.Contains(file) && overlap > 0 ? 20 + overlap
                        : overlap >= 2 ? overlap : 0;
                    return (entry.Subject, Vote: vote, Score: score);
                })
                .Where(item => item.Score > 0)
                .OrderByDescending(item => item.Score).ThenByDescending(item => item.Vote.At)
                .Select(item => new FeedbackLesson(item.Vote.Verdict, item.Subject.Finding, item.Vote.Reason, item.Subject.Path))
                .Distinct().Take(6).ToArray();
        }
    }

    private static string Verdict(Entry entry) =>
        entry.Votes.All(vote => vote.Verdict == entry.Votes[0].Verdict) ? entry.Votes[0].Verdict : "conflicted";

    internal static HashSet<string> Terms(string text) => WordPattern().Matches(text.ToLowerInvariant())
        .Select(word => word.Value).Where(word => !CommonTerms.Contains(word)).Distinct(StringComparer.Ordinal).Take(128).ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex("^[a-f0-9]{32}(:[1-5])?$")]
    private static partial Regex ReferencePattern();

    [GeneratedRegex("[a-z][a-z0-9]{3,}")]
    private static partial Regex WordPattern();
}
