using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Saadi;

public sealed class JiraClient(HttpClient http, Settings settings)
{
    public async Task<Ticket> Get(string key, CancellationToken ct)
    {
        var config = settings.Jira;
        var auth = config.Email.Length == 0
            ? new AuthenticationHeaderValue("Bearer", config.Token)
            : new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{config.Email}:{config.Token}")));
        var issue = await HttpJson.Send(http, HttpMethod.Get,
            HttpJson.Join(config.BaseUrl, $"rest/api/3/issue/{key}?fields=summary,description,comment"), auth, null, "Jira", ct);
        var fields = issue.GetProperty("fields");
        var comments = fields.TryGetProperty("comment", out var block) && block.TryGetProperty("comments", out var list)
            ? list.EnumerateArray().TakeLast(5).Select(x => Data.Clip(ReadDocument(x.GetProperty("body")), 1800)).ToArray()
            : [];
        return new(key, Data.Clip(fields.GetProperty("summary").GetString(), 500),
            Data.Clip(ReadDocument(fields.GetProperty("description")), 6500),
            HttpJson.Join(config.BrowseBaseUrl.Length > 0 ? config.BrowseBaseUrl : config.BaseUrl, $"browse/{key}"), comments);
    }

    private static string ReadDocument(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.String) return node.GetString() ?? "";
        if (node.ValueKind != JsonValueKind.Object) return "";
        if (node.TryGetProperty("text", out var text)) return text.GetString() ?? "";
        if (!node.TryGetProperty("content", out var children) || children.ValueKind != JsonValueKind.Array) return "";
        var separator = node.TryGetProperty("type", out var type) && type.GetString() is "paragraph" or "heading" ? "" : "\n";
        return string.Join(separator, children.EnumerateArray().Select(ReadDocument));
    }
}
