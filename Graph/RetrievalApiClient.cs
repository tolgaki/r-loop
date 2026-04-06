using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using RetrievalLoop.Auth;

namespace RetrievalLoop.Graph;

public sealed class RetrievalApiClient : IDisposable
{
    private readonly MsalAuthService _authService;
    private readonly HttpClient _http;

    public RetrievalApiClient(MsalAuthService authService)
    {
        _authService = authService;
        _http = new HttpClient
        {
            BaseAddress = new Uri("https://graph.microsoft.com/v1.0/"),
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public void Dispose() => _http.Dispose();

    public async Task<RetrievalResponse> SearchAsync(
        string queryString,
        string dataSource,
        int maxResults = 10,
        string? filterExpression = null,
        CancellationToken ct = default)
    {
        var request = new RetrievalRequest
        {
            QueryString = queryString.Length > 1500 ? queryString[..1500] : queryString,
            DataSource = dataSource,
            MaximumNumberOfResults = Math.Clamp(maxResults, 1, 25),
            ResourceMetadata = ["title", "author"],
            FilterExpression = filterExpression
        };

        var json = JsonSerializer.Serialize(request, RetrievalJsonContext.Default.RetrievalRequest);
        return await SendWithRetryAsync(json, dataSource, ct);
    }

    private async Task<RetrievalResponse> SendWithRetryAsync(
        string json,
        string dataSource,
        CancellationToken ct,
        bool authRetried = false,
        bool rateLimitRetried = false)
    {
        var token = await _authService.GetTokenAsync(dataSource, ct, forceRefresh: authRetried);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "copilot/retrieval")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await _http.SendAsync(httpRequest, ct);

        if (response.StatusCode == HttpStatusCode.Unauthorized && !authRetried)
        {
            return await SendWithRetryAsync(json, dataSource, ct, authRetried: true, rateLimitRetried);
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests && !rateLimitRetried)
        {
            var retryAfter = GetRetryDelay(response);
            Console.Error.WriteLine($"[Rate limited] Waiting {retryAfter.TotalSeconds:F0}s...");
            await Task.Delay(retryAfter, ct);
            return await SendWithRetryAsync(json, dataSource, ct, authRetried, rateLimitRetried: true);
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            var errorMessage = TryExtractGraphError(body)
                ?? $"HTTP {(int)response.StatusCode}";
            throw new HttpRequestException(
                $"Retrieval API error: {errorMessage}");
        }

        var responseBody = await response.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize(responseBody, RetrievalJsonContext.Default.RetrievalResponse)
            ?? new RetrievalResponse();
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is TimeSpan delta)
            return delta;
        if (retryAfter?.Date is DateTimeOffset date)
        {
            var delay = date - DateTimeOffset.UtcNow;
            return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
        }
        return TimeSpan.FromSeconds(10);
    }

    private static string? TryExtractGraphError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error)
                && error.TryGetProperty("code", out var code)
                && error.TryGetProperty("message", out var message))
            {
                return $"{code.GetString()}: {message.GetString()}";
            }
        }
        catch (JsonException) { }
        return null;
    }
}
