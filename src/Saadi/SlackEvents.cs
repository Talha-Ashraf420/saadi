using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Saadi;

internal static class SlackEvents
{
    internal static async Task<IResult> Handle(HttpRequest request, SlackClient slack, Settings settings, LocalTaskStore local,
        ILogger<LocalTaskStore> log, CancellationToken ct)
    {
        if (!request.HasJsonContentType()) return Results.StatusCode(415);
        using var reader = new StreamReader(request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        var body = await reader.ReadToEndAsync(ct);
        if (!slack.Verify(request.Headers["X-Slack-Request-Timestamp"].ToString(), request.Headers["X-Slack-Signature"].ToString(), body))
            return Results.Unauthorized();
        JsonDocument payload;
        try { payload = JsonDocument.Parse(body); }
        catch (JsonException) { return Results.BadRequest(); }

        using (payload)
        {
            var root = payload.RootElement;
            if (Field(root, "type") == "url_verification")
            {
                var challenge = Field(root, "challenge");
                return challenge.Length is > 0 and <= 200 ? Results.Json(new { challenge }) : Results.BadRequest();
            }

            if (settings.Demo || Field(root, "type") != "event_callback" || Field(root, "team_id") != settings.Slack.TeamId ||
                !root.TryGetProperty("event", out var message) || message.ValueKind != JsonValueKind.Object)
                return Results.Ok();

            var type = Field(message, "type");
            var user = Field(message, "user");
            var channel = Field(message, "channel");
            var ts = Field(message, "ts");
            var priorThread = Field(message, "thread_ts");
            var raw = Field(message, "text");
            if (type is not ("app_mention" or "message") || message.TryGetProperty("bot_id", out _) ||
                Field(message, "subtype").Length > 0 || user == settings.Slack.BotUserId ||
                !LocalTaskRules.ValidSlackUser(user) || !LocalTaskRules.ValidChannel(channel) ||
                !LocalTaskRules.ValidTimestamp(ts) || (priorThread.Length > 0 && !LocalTaskRules.ValidTimestamp(priorThread)))
                return Results.Ok();

            var direct = channel.StartsWith('D') && Field(message, "channel_type") == "im" && type == "message";
            if (channel.StartsWith('D') && !direct) return Results.Ok();
            var tag = settings.Slack.BotUserId.Length == 0 ? "" : $"<@{settings.Slack.BotUserId}>";
            var mentioned = type == "app_mention" && tag.Length > 0 && raw.Contains(tag, StringComparison.Ordinal);
            var thread = direct ? (priorThread.Length == 0 ? null : priorThread) : (priorThread.Length == 0 ? ts : priorThread);
            var key = $"{settings.Slack.TeamId}:{channel}:{user}:{(direct ? "dm" : thread)}";
            var active = local.ActiveProject(key, user);
            if (!direct && !mentioned && (priorThread.Length == 0 || active is null ||
                (tag.Length > 0 && raw.Contains(tag, StringComparison.Ordinal)))) return Results.Ok();
            if (!direct && (Field(message, "channel_type") == "mpim" || Field(message, "channel_type") == "im"))
                return Results.Ok();

            var allowed = settings.LocalProjects
                .Where(pair => pair.Value.SlackUserIds.Contains(user, StringComparer.Ordinal) &&
                    (direct || pair.Value.SlackChannelIds.Contains(channel, StringComparer.Ordinal))).ToArray();
            if (allowed.Length == 0) return Results.Ok();
            var text = (tag.Length > 0 ? raw.Replace(tag, "", StringComparison.Ordinal) : raw).ReplaceLineEndings("\n").Trim();
            if (!LocalTaskRules.ValidPrompt(text))
                return Results.Ok();

            var named = allowed.Where(pair => MentionsName(text, pair.Key) || MentionsName(text, pair.Value.Name)).ToArray();
            var project = named.Length == 1 ? named[0].Key
                : named.Length == 0 && active is not null && allowed.Any(pair => pair.Key == active) ? active
                : allowed.Length == 1 ? allowed[0].Key : null;
            if (project is null)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    var names = allowed.Select(pair => string.IsNullOrWhiteSpace(pair.Value.Name) ? pair.Key : pair.Value.Name);
                    await slack.ReplyText(channel, thread,
                        $"Which project should I look at? Include its name in your question. I can help with {string.Join(", ", names)}.",
                        deadline.Token);
                }
                catch (Exception ex) when (ex is IntegrationException or HttpRequestException or OperationCanceledException)
                {
                    log.LogWarning("Could not send a Slack project clarification.");
                }
                return Results.Ok();
            }

            var task = local.Submit(project, "chat", text, user, $"message:{channel}:{ts}", new(key, channel, thread));
            if (task is null) return Results.StatusCode(503);
            log.LogInformation("Slack conversation task {JobId} for {Project} accepted ({State}).", task.Id, project, task.State);
            return Results.Ok();
        }
    }

    private static string Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() ?? "" : "";

    private static bool MentionsName(string text, string name) =>
        name.Length > 0 && Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(name)}(?![\p{{L}}\p{{N}}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
