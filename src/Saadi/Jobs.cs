using System.Threading.Channels;

namespace Saadi;

public sealed class JobQueue
{
    private sealed record Entry(JobRequest Request, JobResult Result);
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Owner, string Key), string> deliveries = new();
    private readonly Channel<JobRequest> queue = Channel.CreateBounded<JobRequest>(new BoundedChannelOptions(24) { SingleReader = true });

    public JobResult? Submit(string ticket, string action, string owner, SlackDelivery? delivery)
    {
        lock (gate)
        {
            if (delivery is not null && deliveries.TryGetValue((owner, delivery.Key), out var existing))
                return jobs[existing].Result;

            if (jobs.Count >= 256)
            {
                var completed = jobs.FirstOrDefault(pair => pair.Value.Result.Status is "completed" or "failed");
                if (completed.Key is null) return null;
                jobs.Remove(completed.Key);
                if (completed.Value.Request.Delivery is { } old)
                    deliveries.Remove((completed.Value.Request.Owner, old.Key));
            }

            var id = Guid.NewGuid().ToString("N");
            var request = new JobRequest(id, ticket, action, owner, delivery);
            var result = new JobResult(id, ticket, action, "queued");
            if (!queue.Writer.TryWrite(request)) return null;
            jobs[id] = new(request, result);
            if (delivery is not null) deliveries[(owner, delivery.Key)] = id;
            return result;
        }
    }

    public JobResult? Get(string id, string owner)
    {
        lock (gate) return jobs.TryGetValue(id, out var entry) && entry.Request.Owner == owner ? entry.Result : null;
    }

    internal void Set(JobResult result)
    {
        lock (gate) jobs[result.Id] = jobs[result.Id] with { Result = result };
    }

    internal IAsyncEnumerable<JobRequest> Read(CancellationToken ct) => queue.Reader.ReadAllAsync(ct);
}

public sealed class JobWorker(JobQueue jobs, Agent agent, SlackClient slack, ILogger<JobWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in jobs.Read(stoppingToken))
        {
            JobResult result = new(job.Id, job.Ticket, job.Action, "running");
            jobs.Set(result);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            try
            {
                result = await agent.Run(job, deadline.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (IntegrationException ex)
            {
                result = result with { Status = "failed", Error = ex.Message };
            }
            catch (OperationCanceledException)
            {
                result = result with { Status = "failed", Error = "An upstream request or this job timed out. Check GitHub for a fix branch before retrying." };
            }
            catch (Exception ex)
            {
                logger.LogWarning("Job {JobId} encountered {ErrorType}.", job.Id, ex.GetType().Name);
                result = result with { Status = "failed", Error = "Saadi received an unexpected response. Check the service logs." };
            }

            jobs.Set(result);
            if (job.Delivery is not null)
            {
                using var deliveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deliveryDeadline.CancelAfter(TimeSpan.FromSeconds(20));
                try { await slack.Deliver(job.Delivery.User, result, deliveryDeadline.Token); }
                catch (Exception ex)
                {
                    logger.LogWarning("Slack delivery failed for job {JobId} ({ErrorType}). The requester can still use /bug status.",
                        job.Id, ex.GetType().Name);
                }
            }
        }
    }
}
