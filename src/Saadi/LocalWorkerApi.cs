namespace Saadi;

internal static class LocalWorkerApi
{
    public static void MapLocalWorkers(this WebApplication app)
    {
        app.MapPost("/worker/{project}/claim", (string project, HttpRequest request, Settings settings,
            LocalTaskStore tasks, FeedbackStore feedback, ILogger<LocalTaskStore> log) =>
        {
            if (!Authorize(project, request, settings)) return Results.Unauthorized();
            var assignment = tasks.Claim(project);
            if (assignment is null) return Results.NoContent();
            log.LogInformation("Local task {JobId} for {Project} claimed by laptop worker.", assignment.Id, project);
            return Results.Ok(assignment.Action is "task" or "chat"
                ? assignment with { PriorFeedback = feedback.ForLocal(project, assignment.Prompt) } : assignment);
        });

        app.MapPost("/worker/{project}/complete", async (string project, LocalCompletion result, HttpRequest request,
            Settings settings, LocalTaskStore tasks, SlackClient slack, FeedbackStore feedback, ILogger<LocalTaskStore> log, CancellationToken ct) =>
        {
            if (!Authorize(project, request, settings)) return Results.Unauthorized();
            if (!LocalTaskRules.ValidResult(result)) return Results.BadRequest();
            var completed = tasks.Complete(project, result, feedback);
            if (completed is not { } update) return Results.Conflict();
            if (update.NewResult)
            {
                log.LogInformation("Local task {JobId} for {Project} finished with {State} ({Mode}).",
                    update.Task.Id, project, update.Task.State, result.Mode ?? update.Task.Action);
                if (settings.LocalProjects[project].SlackUserIds.Contains(update.Task.User, StringComparer.Ordinal))
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(12));
                    try
                    {
                        if (update.Task.Conversation is { } conversation)
                        {
                            if (conversation.Channel.StartsWith('D') ||
                                settings.LocalProjects[project].SlackChannelIds.Contains(conversation.Channel, StringComparer.Ordinal))
                                await slack.ReplyText(conversation.Channel, conversation.Thread,
                                    LocalTaskStore.RenderConversation(update.Task), deadline.Token);
                        }
                        else await slack.DeliverText(update.Task.User, LocalTaskStore.Render(update.Task), deadline.Token);
                    }
                    catch (Exception ex) when (ex is IntegrationException or HttpRequestException or OperationCanceledException)
                    {
                        log.LogWarning("Slack result delivery failed for local task {JobId}. Check task status using its ID.", update.Task.Id);
                    }
                }
            }
            return Results.Ok(new { update.Task.Id, update.Task.State });
        });
    }

    private static bool Authorize(string project, HttpRequest request, Settings settings) =>
        !settings.Demo && LocalTaskRules.ValidProject(project) && settings.LocalProjects.TryGetValue(project, out var configured) &&
        Secure.Equals($"Bearer {configured.WorkerToken}", request.Headers.Authorization.ToString());
}
