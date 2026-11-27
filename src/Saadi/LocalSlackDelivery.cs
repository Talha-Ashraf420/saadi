using System.Text.Json;

namespace Saadi;

internal sealed class LocalSlackDelivery(LocalTaskStore tasks, SlackClient slack, Settings settings,
    ILogger<LocalSlackDelivery> log) : BackgroundService
{
    private const int MaxAttempts = 12;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (settings.Demo || settings.LocalProjects.Count == 0) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        DateTimeOffset? rateLimitedUntil = null;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var now = DateTimeOffset.UtcNow;
            if (rateLimitedUntil > now) continue;
            while (!stoppingToken.IsCancellationRequested && tasks.NextSlackPublication(DateTimeOffset.UtcNow) is { } task)
            {
                rateLimitedUntil = await Publish(task, stoppingToken);
                if (rateLimitedUntil > DateTimeOffset.UtcNow) break;
            }
        }
    }

    private async Task<DateTimeOffset?> Publish(LocalTask task, CancellationToken ct)
    {
        var stage = task.SlackStage;
        var publication = task.Publication!;
        var attempt = (publication.AttemptedStage == stage ? publication.Attempts : 0) + 1;
        if (!tasks.CanPublish(task))
        {
            Stop(task, publication, attempt, "access_removed");
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var timestamp = await Send(task, publication.Timestamp, timeout.Token);
            tasks.RecordSlackPublication(task.Id, new(stage, timestamp));
            log.LogInformation("Slack delivery sent for local task {JobId} in {Project}. Stage={Stage} Attempt={Attempt}.",
                task.Id, task.Project, stage, attempt);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is IntegrationException or HttpRequestException or OperationCanceledException or JsonException)
        {
            var (reason, retry, rateLimited) = ex switch
            {
                UpstreamException http => ($"http_{http.Status}", http.Status is 408 or 429 or >= 500, http.Status == 429),
                SlackRejected error => (error.Code,
                    error.Code is "internal_error" or "fatal_error" or "service_unavailable" or "request_timeout" or "ratelimited",
                    error.Code == "ratelimited"),
                HttpRequestException => ("network_error", true, false),
                OperationCanceledException => ("timed_out", true, false),
                JsonException or SlackInvalidResponse => ("invalid_response", true, false),
                _ => ("invalid_response", false, false)
            };
            var now = DateTimeOffset.UtcNow;
            var retryAt = (ex as UpstreamException)?.RetryAt;
            var backoff = now.AddSeconds(Math.Min(900, Math.Pow(2, attempt)));
            var next = retryAt > backoff ? retryAt.Value : backoff;
            if (retry && attempt < MaxAttempts)
            {
                tasks.RecordSlackPublication(task.Id, publication with
                {
                    Attempts = attempt, RetryAt = next, AttemptedStage = stage, Failed = null
                });
                log.LogWarning("Slack delivery retry scheduled for local task {JobId} in {Project}. Stage={Stage} Attempt={Attempt} Reason={Reason} RetryAt={RetryAt:u}.",
                    task.Id, task.Project, stage, attempt, reason, next);
            }
            else Stop(task, publication, attempt, reason);
            return rateLimited ? next : null;
        }
    }

    private void Stop(LocalTask task, SlackPublication publication, int attempt, string reason)
    {
        tasks.RecordSlackPublication(task.Id, publication with
        {
            Attempts = attempt, RetryAt = null, AttemptedStage = task.SlackStage, Failed = task.SlackStage
        });
        log.LogWarning("Slack delivery failed for local task {JobId} in {Project}. Stage={Stage} Attempt={Attempt} Reason={Reason}.",
            task.Id, task.Project, task.SlackStage, attempt, reason);
    }

    private async Task<string?> Send(LocalTask task, string? timestamp, CancellationToken ct)
    {
        if (task.Conversation is not { } conversation)
        {
            await slack.DeliverText(task.User, LocalTaskStore.Render(task), ct);
            return null;
        }

        var message = task.SlackStage switch
        {
            "waiting" => "Waiting for your laptop to pick this up.",
            "working" => "I’m working on your request.",
            _ => LocalTaskStore.RenderConversation(task)
        };
        if (timestamp is not null)
        {
            try
            {
                await slack.UpdateText(conversation.Channel, timestamp, message, ct);
                return timestamp;
            }
            catch (SlackRejected ex) when (ex.Code == "message_not_found")
            {
                // The status message was deleted. Post in the original conversation.
            }
        }
        return await slack.ReplyText(conversation.Channel, SlackConversation.Parent(task), message, ct);
    }
}
