using System.Threading.Channels;

namespace Saadi;

public sealed class JobQueue : IDisposable
{
    internal sealed record Entry(JobRequest Request, JobResult Result, DateTimeOffset Created,
        DateTimeOffset? CheckDeadline = null, DateTimeOffset? NextCheck = null);

    private readonly object gate = new();
    private readonly string? path;
    private readonly FileStream? writerLock;
    private readonly Channel<bool> wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true
    });
    private Dictionary<string, Entry> jobs;

    public JobQueue(Settings settings)
    {
        var loaded = Array.Empty<Entry>();
        if (!settings.Demo)
        {
            path = Path.GetFullPath(settings.JobStorePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            writerLock = new FileStream($"{path}.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            loaded = StateFile.Read<Entry>(path);
        }
        jobs = loaded.Select(Recover).ToDictionary(entry => entry.Request.Id, StringComparer.Ordinal);
        if (loaded.Any(entry => entry.Result.Status == "running")) Save(jobs);
        wake.Writer.TryWrite(true);
    }

    public JobResult? Submit(string ticket, string action, string owner, SlackDelivery? delivery,
        PullTarget? pull = null, string? dedupKey = null, ReviewFixTarget? reviewFix = null)
    {
        lock (gate)
        {
            var key = dedupKey ?? delivery?.Key;
            if (key is not null)
            {
                var existing = jobs.Values.FirstOrDefault(entry => entry.Request.Owner == owner && entry.Request.DedupKey == key);
                if (existing is not null) return existing.Result;
            }
            if (jobs.Values.Count(entry => entry.Result.Status is "queued" or "running") >= 24 ||
                jobs.Values.Count(entry => entry.Result.Status == "checking") >= 40)
                return null;

            var staged = new Dictionary<string, Entry>(jobs, StringComparer.Ordinal);
            if (staged.Count >= 256)
            {
                // Keep recent webhook subjects long enough for duplicate deliveries.
                var completed = staged.Values.Where(entry => IsTerminal(entry.Result.Status))
                    .OrderBy(entry => entry.Created).FirstOrDefault();
                if (completed is null) return null;
                staged.Remove(completed.Request.Id);
            }
            var id = Guid.NewGuid().ToString("N");
            var request = new JobRequest(id, ticket, action, owner, delivery, pull, key, reviewFix);
            var result = new JobResult(id, ticket, action, "queued");
            staged[id] = new(request, result, DateTimeOffset.UtcNow);
            Save(staged);
            wake.Writer.TryWrite(true);
            return result;
        }
    }

    public JobResult? Get(string id, string owner)
    {
        lock (gate)
            return jobs.TryGetValue(id, out var entry) && (entry.Request.Owner == owner || owner == "api" && entry.Request.Owner == "github")
                ? entry.Result : null;
    }

    public JobResult[] Recent(string owner, int limit)
    {
        lock (gate)
            return jobs.Values.Where(entry => entry.Request.Owner == owner || owner == "api" && entry.Request.Owner == "github")
                .OrderByDescending(entry => entry.Created).Take(limit).Select(entry => entry.Result).ToArray();
    }

    public (string Project, ReviewFixTarget Target)? FindReview(string reference)
    {
        var parts = reference.Split(':', 2);
        if (parts.Length != 2 || !int.TryParse(parts[1], out var index)) return null;
        lock (gate)
        {
            if (!jobs.TryGetValue(parts[0], out var entry) || entry.Request.Pull is not { } pull ||
                entry.Result.Review is not { Published: true } result || index < 1 || index > result.Findings.Length)
                return null;
            return (entry.Request.Ticket, new(pull, result.Findings[index - 1]));
        }
    }

    internal FeedbackSubject? FindFeedbackSubject(string reference)
    {
        var parts = reference.Split(':', 2);
        lock (gate)
        {
            if (!jobs.TryGetValue(parts[0], out var entry) || entry.Result.Status != "completed") return null;
            if (parts.Length == 2 && entry.Request.Pull is { } pull &&
                entry.Result.Review is { Published: true } review && int.TryParse(parts[1], out var index) &&
                index >= 1 && index <= review.Findings.Length)
            {
                var finding = review.Findings[index - 1];
                return new(reference, entry.Request.Ticket, entry.Request.Owner, finding.Problem,
                    Repository: pull.Repository, Path: finding.Path);
            }
            if (parts.Length == 1 && entry.Result.Investigation is { } report)
                return new(reference, entry.Request.Ticket.Split('-')[0], entry.Request.Owner,
                    Data.Clip(report.Summary, 700), Ticket: entry.Request.Ticket, ContextTitle: report.TicketTitle);
            return null;
        }
    }

    internal Entry? Take()
    {
        lock (gate)
        {
            var entry = jobs.Values.Where(item => item.Result.Status == "queued").OrderBy(item => item.Created).FirstOrDefault();
            if (entry is null) return null;
            var running = entry with { Result = entry.Result with { Status = "running" } };
            Update(running);
            return running;
        }
    }

    internal void Finish(JobResult result, DateTimeOffset? deadline = null, DateTimeOffset? nextCheck = null)
    {
        lock (gate)
            Update(jobs[result.Id] with { Result = result, CheckDeadline = deadline, NextCheck = nextCheck });
    }

    internal Entry[] Due(DateTimeOffset now)
    {
        lock (gate)
            return jobs.Values.Where(entry => entry.Result.Status == "checking" && entry.NextCheck <= now)
                .OrderBy(entry => entry.NextCheck).Take(10).ToArray();
    }

    internal ValueTask<bool> Wait(CancellationToken ct) => wake.Reader.ReadAsync(ct);

    public void Dispose() => writerLock?.Dispose();

    private void Update(Entry entry)
    {
        var staged = new Dictionary<string, Entry>(jobs, StringComparer.Ordinal) { [entry.Request.Id] = entry };
        Save(staged);
    }

    private void Save(Dictionary<string, Entry> state)
    {
        if (path is not null) StateFile.Write(path, state.Values);
        jobs = state;
    }

    private static Entry Recover(Entry entry)
    {
        if (entry.Result.Status != "running") return entry;
        return entry.Request.Action == "investigate"
            ? entry with { Result = entry.Result with { Status = "queued" } }
            : entry with { Result = entry.Result with { Status = "interrupted",
                Error = "Saadi restarted during this job. Check GitHub for its draft branch or review before retrying." } };
    }

    private static bool IsTerminal(string status) => status is "completed" or "failed" or "interrupted";
}

public sealed class JobWorker(JobQueue jobs, Agent agent, SlackClient slack, Settings settings, ILogger<JobWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A failure in either loop stops the worker instead of leaving half the processing running.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var jobsLoop = ProcessJobs(stop.Token);
        var checksLoop = ProcessChecks(stop.Token);
        await Task.WhenAny(jobsLoop, checksLoop);
        await stop.CancelAsync();
        await Task.WhenAll(jobsLoop, checksLoop);
    }

    private async Task ProcessJobs(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (jobs.Take() is not { } work)
            {
                await jobs.Wait(stoppingToken);
                continue;
            }

            var job = work.Request;
            var result = work.Result;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            try
            {
                if (job.Owner != "github" && !settings.CanRun(job.Ticket, job.Action, job.Delivery?.User))
                    throw new IntegrationException("The requester no longer has access to this project action.");
                result = await agent.Run(job, deadline.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (IntegrationException ex) { result = result with { Status = "failed", Error = ex.Message }; }
            catch (OperationCanceledException)
            {
                result = result with { Status = "failed", Error = "An upstream request or this job timed out. Check GitHub before retrying a write." };
            }
            catch (Exception ex)
            {
                logger.LogWarning("Job {JobId} encountered {ErrorType}.", job.Id, ex.GetType().Name);
                result = result with { Status = "failed", Error = "Saadi received an unexpected response. Check the service logs." };
            }

            var checking = result.Status == "checking";
            jobs.Finish(result, checking ? DateTimeOffset.UtcNow.AddMinutes(settings.CheckTimeoutMinutes) : null,
                checking ? DateTimeOffset.UtcNow : null);
            await Notify(job, result, stoppingToken);
        }
    }

    private async Task ProcessChecks(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.CheckPollSeconds));
        while (await timer.WaitForNextTickAsync(ct))
        {
            foreach (var entry in jobs.Due(DateTimeOffset.UtcNow))
                await Check(entry, ct);
        }
    }

    private async Task Check(JobQueue.Entry entry, CancellationToken ct)
    {
        var fix = entry.Result.Fix!;
        var expired = entry.CheckDeadline <= DateTimeOffset.UtcNow;
        Verification verification;
        if (expired)
            verification = new("unverified", "The verification window ended before all checks passed.", fix.CheckResult?.Checks ?? []);
        else
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                verification = await agent.VerifyDraft(fix.Draft!, deadline.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Could not load checks for job {JobId} ({Type}).", entry.Request.Id, ex.GetType().Name);
                verification = new("pending", "GitHub checks could not be loaded yet. Saadi will retry.", fix.CheckResult?.Checks ?? []);
            }
        }

        var waiting = verification.State == "pending";
        var result = entry.Result with
        {
            Status = waiting ? "checking" : "completed",
            Fix = fix with { Verification = verification.Message, CheckResult = verification }
        };
        jobs.Finish(result, waiting ? entry.CheckDeadline : null,
            waiting ? DateTimeOffset.UtcNow.AddSeconds(settings.CheckPollSeconds) : null);
        if (!waiting) await Notify(entry.Request, result, ct);
    }

    private async Task Notify(JobRequest job, JobResult result, CancellationToken stoppingToken)
    {
        if (job.Delivery is null || !settings.CanRun(job.Ticket, job.Action, job.Delivery.User)) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try { await slack.Deliver(job.Delivery.User, result, deadline.Token); }
        catch (Exception ex)
        {
            logger.LogWarning("Slack delivery failed for job {JobId} ({ErrorType}). The requester can still use /bug status.",
                job.Id, ex.GetType().Name);
        }
    }
}
