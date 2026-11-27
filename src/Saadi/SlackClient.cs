using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Saadi;

public sealed record SlackContext(string[] Notes, bool ThreadsIncomplete);

internal sealed class SlackRejected(string code) : IntegrationException("Slack rejected the request.")
{
    public string Code { get; } = code;
}

internal sealed class SlackInvalidResponse() : IntegrationException("Slack returned an invalid message response.");

public sealed class SlackClient(HttpClient http, Settings settings)
{
    public bool Verify(string timestamp, string signature, string body)
    {
        if (settings.Slack.SigningSecret.Length == 0 || !long.TryParse(timestamp, out var seconds) ||
            Math.Abs((decimal)DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds) > 300) return false;
        var computed = HMACSHA256.HashData(Encoding.UTF8.GetBytes(settings.Slack.SigningSecret),
            Encoding.UTF8.GetBytes($"v0:{timestamp}:{body}"));
        return Secure.Equals($"v0={Convert.ToHexStringLower(computed)}", signature);
    }

    public async Task<SlackContext> Context(string[] channels, string ticketKey, CancellationToken ct)
    {
        if (settings.Slack.BotToken.Length == 0) return new([], false);
        var ticket = new Regex($@"(?<![A-Z0-9-]){Regex.Escape(ticketKey)}(?![A-Z0-9-])", RegexOptions.IgnoreCase);
        var notes = new List<string>();
        var threads = new List<(string Channel, string Timestamp)>();
        foreach (var channel in channels.Distinct().Take(4))
        {
            var response = await Call(HttpMethod.Get,
                $"conversations.history?channel={Uri.EscapeDataString(channel)}&limit=40", null, ct);
            foreach (var message in response.GetProperty("messages").EnumerateArray())
            {
                var text = message.TryGetProperty("text", out var value) ? value.GetString() ?? "" : "";
                if (!ticket.IsMatch(text)) continue;
                notes.Add(Data.Clip(text, 1200));
                if (threads.Count < 2 && message.TryGetProperty("reply_count", out var count) && count.TryGetInt32(out var replies)
                    && replies > 0 && message.TryGetProperty("ts", out var date) && date.GetString() is { } timestamp)
                    threads.Add((channel, timestamp));
                if (notes.Count >= 4) break;
            }
            if (notes.Count >= 4) break;
        }

        var incomplete = false;
        foreach (var thread in threads)
        {
            try
            {
                var reply = await Call(HttpMethod.Get,
                    $"conversations.replies?channel={Uri.EscapeDataString(thread.Channel)}&ts={Uri.EscapeDataString(thread.Timestamp)}&limit=8", null, ct);
                notes.AddRange(reply.GetProperty("messages").EnumerateArray().Skip(1).Take(3)
                    .Where(message => message.TryGetProperty("text", out _))
                    .Select(message => Data.Clip(message.GetProperty("text").GetString(), 1200)));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IntegrationException or HttpRequestException or OperationCanceledException)
            {
                incomplete = true;
            }
        }
        return new(notes.ToArray(), incomplete);
    }

    public Task Deliver(string user, JobResult result, CancellationToken ct) => DeliverText(user, Header(result), ct);

    public async Task DeliverText(string user, string message, CancellationToken ct)
    {
        var conversation = await Call(HttpMethod.Post, "conversations.open", new { users = user }, ct);
        if (!conversation.TryGetProperty("channel", out var channel) || channel.ValueKind != JsonValueKind.Object ||
            !channel.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { } channelId || !LocalTaskRules.ValidChannel(channelId))
            throw new SlackInvalidResponse();
        await ReplyText(channelId, null, message, ct);
    }

    public async Task<string> ReplyText(string channel, string? thread, string message, CancellationToken ct)
    {
        var body = new Dictionary<string, object>
        {
            ["channel"] = channel,
            ["text"] = message,
            ["mrkdwn"] = false,
            ["unfurl_links"] = false,
            ["unfurl_media"] = false
        };
        if (thread is not null)
        {
            body["thread_ts"] = thread;
            body["reply_broadcast"] = false;
        }
        var response = await Call(HttpMethod.Post, "chat.postMessage", body, ct);
        if (response.TryGetProperty("ts", out var timestamp) && timestamp.ValueKind == JsonValueKind.String &&
            timestamp.GetString() is { } ts && LocalTaskRules.ValidTimestamp(ts)) return ts;
        throw new SlackInvalidResponse();
    }

    internal Task UpdateText(string channel, string timestamp, string message, CancellationToken ct) =>
        Call(HttpMethod.Post, "chat.update", new
        {
            channel,
            ts = timestamp,
            text = message.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;"),
            parse = "full"
        }, ct);

    private async Task<JsonElement> Call(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var response = await HttpJson.Send(http, method, HttpJson.Join(settings.Slack.ApiBase, path),
            new("Bearer", settings.Slack.BotToken), body, "Slack", ct);
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("ok", out var ok))
            throw new SlackInvalidResponse();
        if (ok.ValueKind != JsonValueKind.True)
        {
            var code = response.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                ? error.GetString() ?? "" : "";
            throw new SlackRejected(code.Length is > 0 and <= 64 && code.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
                ? code : "unknown");
        }
        return response;
    }

    public static string Header(JobResult result)
    {
        var top = $"{result.Ticket} · {result.Status} · {result.Id}";
        if (result.Investigation is { } report)
            return $"{top}\n\n{report.Summary}\n\nImpact: {report.Impact}\nNext step: {report.NextStep}\nReproduced: no\n\n{string.Join('\n', report.Evidence)}\n{string.Join('\n', report.Warnings)}\n\nRecord feedback with /bug feedback {result.Id} confirmed|false-alarm REASON.";
        if (result.Fix is { } fix)
        {
            var checks = fix.CheckResult?.Checks.Select(check => $"{check.Name}: {check.State} {check.Url}") ?? [];
            return $"{top}\n\n{fix.Summary}\n{fix.Verification}\n{fix.PullRequestUrl}\n{string.Join('\n', checks)}";
        }
        if (result.Wiki is { } wiki)
            return $"{top}\n\n{wiki.Summary}\n{wiki.PullRequestUrl}";
        return result.Error is null ? top : $"{top}\n\n{result.Error}";
    }
}

internal static class Secure
{
    public static bool Equals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
}
