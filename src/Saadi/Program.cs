using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Saadi;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 500_000);
var settings = builder.Configuration.GetSection("Saadi").Get<Settings>() ?? new Settings();
settings.Validate();

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(new HttpClient(new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    PooledConnectionLifetime = TimeSpan.FromMinutes(5)
})
{
    Timeout = TimeSpan.FromSeconds(40),
    MaxResponseContentBufferSize = 12_000_000
});
builder.Services.AddSingleton<JiraClient>();
builder.Services.AddSingleton<GitHubClient>();
builder.Services.AddSingleton<SlackClient>();
builder.Services.AddSingleton<AzureLogsClient>();
if (settings.Demo) builder.Services.AddSingleton<IAgentModel, DemoModel>();
else builder.Services.AddSingleton<IAgentModel, ChatCompletionsModel>();
builder.Services.AddSingleton<Agent>();
builder.Services.AddSingleton<JobQueue>();
builder.Services.AddHostedService<JobWorker>();

var app = builder.Build();
app.MapPost("/github/webhook", GitHubWebhook.Handle);
app.MapGet("/health", () => Results.Ok(new { status = "ok", mode = settings.Demo ? "demo" : "live" }));

app.MapPost("/api/jobs", (Submission request, HttpContext http, JobQueue jobs) =>
{
    if (!ApiAllowed(http)) return Results.Unauthorized();
    if (!TryNormalize(request.Action, request.Ticket, out var action, out var ticket))
        return Results.BadRequest(new { error = "Use investigate APP-123, fix APP-123, fix-review REVIEW_ID:1, or wiki APP." });
    var review = action == "fix-review" ? jobs.FindReview(ticket) : null;
    if (action == "fix-review" && review is null) return Results.NotFound();
    var project = review?.Project ?? ticket;
    if (!settings.CanRun(project, action, null)) return Results.StatusCode(403);
    var job = jobs.Submit(project, action, "api", null, reviewFix: review?.Target);
    return job is null ? Results.StatusCode(429) : Results.Accepted($"/api/jobs/{job.Id}", job);
});

app.MapGet("/api/jobs", (HttpContext http, JobQueue jobs) =>
    ApiAllowed(http) ? Results.Ok(jobs.Recent("api", 30)) : Results.Unauthorized());

app.MapGet("/api/jobs/{id}", (string id, HttpContext http, JobQueue jobs) =>
{
    if (!ApiAllowed(http)) return Results.Unauthorized();
    var job = jobs.Get(id, "api");
    return job is null ? Results.NotFound() : Results.Ok(job);
});

app.MapPost("/slack/commands", async (HttpRequest request, SlackClient slack, JobQueue jobs, CancellationToken ct) =>
{
    if (settings.Demo || !request.HasFormContentType ||
        !request.ContentType!.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        return Results.StatusCode(415);
    using var reader = new StreamReader(request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
    var raw = await reader.ReadToEndAsync(ct);
    if (!slack.Verify(request.Headers["X-Slack-Request-Timestamp"].ToString(), request.Headers["X-Slack-Signature"].ToString(), raw))
        return Results.Unauthorized();
    var form = QueryHelpers.ParseQuery(raw);
    var user = form.GetValueOrDefault("user_id").ToString();
    if (form.GetValueOrDefault("team_id").ToString() != settings.Slack.TeamId ||
        !Regex.IsMatch(user, "^[UW][A-Z0-9]{2,}$") || form.GetValueOrDefault("command").ToString() != "/bug")
        return Results.StatusCode(403);
    var owner = $"slack:{settings.Slack.TeamId}:{user}";
    var arguments = form.GetValueOrDefault("text").ToString().Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    if (arguments.Length != 2) return Reply("Use /bug investigate APP-123, /bug fix APP-123, /bug fix-review REVIEW_ID:1, /bug wiki APP, or /bug status JOB_ID.");
    if (arguments[0].Equals("status", StringComparison.OrdinalIgnoreCase))
    {
        var prior = jobs.Get(arguments[1], owner);
        return Reply(prior is null || !settings.CanRun(prior.Ticket, prior.Action, user)
            ? "No matching job was found." : SlackClient.Header(prior));
    }
    if (!TryNormalize(arguments[0], arguments[1], out var action, out var ticket))
        return Reply("Use investigate APP-123, fix APP-123, fix-review REVIEW_ID:1, or wiki APP.");
    var review = action == "fix-review" ? jobs.FindReview(ticket) : null;
    var project = review?.Project ?? ticket;
    if ((action == "fix-review" && review is null) || !settings.CanRun(project, action, user))
        return Reply("You do not have access to that action for this project, or the finding was not found.");
    var trigger = form.GetValueOrDefault("trigger_id").ToString();
    if (trigger.Length is 0 or > 160) return Results.BadRequest();
    var job = jobs.Submit(project, action, owner, new(user, trigger), reviewFix: review?.Target);
    return job is null ? Reply("The queue is full. Try again shortly.")
        : Reply($"{ticket} {action} request accepted. I’ll send the result privately. To check progress, use /bug status {job.Id}.");
});

app.Run();

bool ApiAllowed(HttpContext http)
{
    if (settings.Demo)
        return http.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip);
    return settings.ApiKey.Length > 0 &&
        Secure.Equals($"Bearer {settings.ApiKey}", http.Request.Headers.Authorization.ToString());
}

static bool TryNormalize(string? rawAction, string? rawTicket, out string action, out string ticket)
{
    action = rawAction?.Trim().ToLowerInvariant() ?? "";
    ticket = rawTicket?.Trim().ToUpperInvariant() ?? "";
    if (action == "fix-review")
    {
        ticket = ticket.ToLowerInvariant();
        return Regex.IsMatch(ticket, "^[a-f0-9]{32}:[1-5]$");
    }
    return action == "wiki" ? Regex.IsMatch(ticket, "^[A-Z][A-Z0-9]{1,14}$")
        : action is "investigate" or "fix" && Regex.IsMatch(ticket, "^[A-Z][A-Z0-9]{1,14}-[1-9][0-9]{0,9}$");
}

static IResult Reply(string text) => Results.Json(new { response_type = "ephemeral", text, mrkdwn = false });
