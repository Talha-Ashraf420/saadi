using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Saadi;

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

    public async Task<string[]> Context(string[] channels, string ticketKey, CancellationToken ct)
    {
        if (settings.Slack.BotToken.Length == 0) return [];
        var ticket = new Regex($@"(?<![A-Z0-9-]){Regex.Escape(ticketKey)}(?![A-Z0-9-])", RegexOptions.IgnoreCase);
        var notes = new List<string>();
        foreach (var channel in channels.Distinct().Take(4))
        {
            var response = await Call(HttpMethod.Get,
                $"conversations.history?channel={Uri.EscapeDataString(channel)}&limit=40", null, ct);
            foreach (var message in response.GetProperty("messages").EnumerateArray())
            {
                var text = message.TryGetProperty("text", out var value) ? value.GetString() ?? "" : "";
                if (!ticket.IsMatch(text)) continue;
                notes.Add(Data.Clip(text, 1200));
                if (notes.Count == 6) return notes.ToArray();
            }
        }
        return notes.ToArray();
    }

    public async Task Deliver(string user, JobResult result, CancellationToken ct)
    {
        var conversation = await Call(HttpMethod.Post, "conversations.open", new { users = user }, ct);
        var channel = conversation.GetProperty("channel").GetProperty("id").GetString();
        await Call(HttpMethod.Post, "chat.postMessage", new
        {
            channel,
            text = Header(result),
            mrkdwn = false,
            unfurl_links = false,
            unfurl_media = false
        }, ct);
    }

    private async Task<JsonElement> Call(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var response = await HttpJson.Send(http, method, HttpJson.Join(settings.Slack.ApiBase, path),
            new("Bearer", settings.Slack.BotToken), body, "Slack", ct);
        if (!response.GetProperty("ok").GetBoolean()) throw new IntegrationException("Slack rejected the request.");
        return response;
    }

    public static string Header(JobResult result)
    {
        var top = $"{result.Ticket} · {result.Status} · {result.Id}";
        if (result.Investigation is { } report)
            return $"{top}\n\n{report.Summary}\n\nImpact: {report.Impact}\nNext step: {report.NextStep}\nReproduced: no\n\n{string.Join('\n', report.Evidence)}\n{string.Join('\n', report.Warnings)}";
        if (result.Fix is { } fix)
            return $"{top}\n\n{fix.Summary}\n{fix.Verification}\n{fix.PullRequestUrl}";
        return result.Error is null ? top : $"{top}\n\n{result.Error}";
    }
}

internal static class Secure
{
    public static bool Equals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
}
