using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Saadi;

public class IntegrationException(string message) : Exception(message);
internal sealed class UpstreamException(string service, int status, DateTimeOffset? retryAt = null)
    : IntegrationException($"{service} returned HTTP {status}.")
{
    public int Status { get; } = status;
    public DateTimeOffset? RetryAt { get; } = retryAt;
}

internal static class HttpJson
{
    public static async Task<JsonElement> Send(HttpClient client, HttpMethod method, string url,
        AuthenticationHeaderValue? auth, object? body, string service, CancellationToken ct,
        string? apiKeyHeader = null, string? apiKey = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = auth;
        request.Headers.UserAgent.ParseAdd("Saadi/0.1");
        request.Headers.Accept.ParseAdd("application/json");
        if (apiKeyHeader is not null && !string.IsNullOrEmpty(apiKey))
            request.Headers.Add(apiKeyHeader, apiKey);
        if (body is not null) request.Content = JsonContent.Create(body, options: Data.Json);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var retry = response.Headers.RetryAfter;
            throw new UpstreamException(service, (int)response.StatusCode,
                retry?.Delta is { } delay ? DateTimeOffset.UtcNow.Add(delay) : retry?.Date);
        }
        if (response.Content.Headers.ContentLength > 12_000_000)
            throw new IntegrationException($"{service} returned an oversized response.");
        return await response.Content.ReadFromJsonAsync<JsonElement>(Data.Json, ct);
    }

    public static string Join(string root, string path) => $"{root.TrimEnd('/')}/{path}";
}
