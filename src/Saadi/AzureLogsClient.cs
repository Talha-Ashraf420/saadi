using System.Net.Http.Headers;

namespace Saadi;

public sealed class AzureLogsClient(HttpClient http)
{
    public async Task<string[]> RecentExceptions(AzureLogsSettings settings, CancellationToken ct)
    {
        var endpoint = Environment.GetEnvironmentVariable("IDENTITY_ENDPOINT");
        var header = Environment.GetEnvironmentVariable("IDENTITY_HEADER");
        if (string.IsNullOrEmpty(endpoint) || string.IsNullOrEmpty(header))
            throw new IntegrationException("Azure Monitor requires a managed identity on this host.");
        var tokenUri = new UriBuilder(endpoint)
        {
            Query = "api-version=2019-08-01&resource=https%3A%2F%2Fapi.loganalytics.azure.com"
        };
        var token = await HttpJson.Send(http, HttpMethod.Get, tokenUri.Uri.AbsoluteUri, null, null, "Azure identity",
            ct, "X-IDENTITY-HEADER", header);
        var query = $"""
            AppExceptions
            | where TimeGenerated > ago(24h) and AppRoleName == '{settings.AppRole}'
            | summarize Count=count() by ExceptionType
            | top 5 by Count desc
            """;
        var logs = await HttpJson.Send(http, HttpMethod.Post,
            $"https://api.loganalytics.azure.com/v1/workspaces/{settings.WorkspaceId}/query",
            new AuthenticationHeaderValue("Bearer", token.GetProperty("access_token").GetString()), new { query }, "Azure Monitor", ct);
        if (logs.TryGetProperty("error", out _)) throw new IntegrationException("Azure Monitor returned partial results.");
        return logs.GetProperty("tables")[0].GetProperty("rows").EnumerateArray()
            .Select(row => $"App exception in the last 24 hours (not tied to this ticket): {Data.Clip(row[0].GetString(), 160)}, count {row[1].GetInt64()}")
            .ToArray();
    }
}
