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

        app.MapPost("/worker/{project}/complete", (string project, LocalCompletion result, HttpRequest request,
            Settings settings, LocalTaskStore tasks, FeedbackStore feedback, ILogger<LocalTaskStore> log) =>
        {
            if (!Authorize(project, request, settings)) return Results.Unauthorized();
            if (!LocalTaskRules.ValidResult(result)) return Results.BadRequest();
            var completed = tasks.Complete(project, result, feedback);
            if (completed is not { } update) return Results.Conflict();
            if (update.NewResult)
                log.LogInformation("Local task {JobId} for {Project} finished with {State} ({Mode}). Slack result queued.",
                    update.Task.Id, project, update.Task.State, result.Mode ?? update.Task.Action);
            return Results.Ok(new { update.Task.Id, update.Task.State });
        });
    }

    private static bool Authorize(string project, HttpRequest request, Settings settings) =>
        !settings.Demo && LocalTaskRules.ValidProject(project) && settings.LocalProjects.TryGetValue(project, out var configured) &&
        Secure.Equals($"Bearer {configured.WorkerToken}", request.Headers.Authorization.ToString());
}
