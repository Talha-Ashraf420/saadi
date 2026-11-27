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
            var tag = settings.Slack.BotUserId.Length == 0 ? "" : $"<@{settings.Slack.BotUserId}>";
            var mentioned = type == "app_mention" && tag.Length > 0 && raw.Contains(tag, StringComparison.Ordinal);
            if (!direct && (!mentioned || channel.StartsWith('D') || Field(message, "channel_type") is "mpim" or "im"))
                return Results.Ok();

            var allowed = settings.LocalProjects
                .Where(pair => pair.Value.SlackUserIds.Contains(user, StringComparer.Ordinal) &&
                    (direct || pair.Value.SlackChannelIds.Contains(channel, StringComparer.Ordinal))).ToArray();
            if (allowed.Length == 0) return Results.Ok();
            var text = (tag.Length > 0 ? raw.Replace(tag, "", StringComparison.Ordinal) : raw).ReplaceLineEndings("\n").Trim();
            if (!LocalTaskRules.ValidPrompt(text))
                return Results.Ok();

            var named = allowed.Where(pair => MentionsName(text, pair.Key) || MentionsName(text, pair.Value.Name))
                .Select(pair => pair.Key).ToArray();
            var conversation = SlackConversation.InThread(settings.Slack.TeamId, channel, user, priorThread.Length == 0 ? ts : priorThread);
            var trigger = $"message:{channel}:{ts}";
            var (task, ignored) = local.SubmitConversation(conversation, user, trigger, text, allowed, named);
            if (ignored) return Results.Ok();
            if (task is null) return Results.StatusCode(503);
            log.LogInformation("Slack conversation task {JobId} for {Project} accepted ({State}).", task.Id, task.Project, task.State);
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
