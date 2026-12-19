using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NoCall;

/// <summary>Result of a call and its metadata: request id, credits charged and balance.</summary>
public sealed record NoCallResponse(JsonElement Result, JsonElement Meta);

/// <summary>One number of a bulk lookup.</summary>
public sealed record BulkInput(string Phone, string? Country = null);

/// <summary>An error answer of the API.</summary>
public sealed class NoCallException : Exception
{
    internal NoCallException(int status, JsonElement? error, TimeSpan? retryAfter)
        : base(Text(error, "message") ?? $"HTTP {status}")
    {
        Status = status;
        Code = Text(error, "code") ?? "http_error";
        RequestId = Text(error, "requestId");
        Details = error is { } e && e.TryGetProperty("details", out var details) ? details : null;
        RetryAfter = retryAfter;
    }

    public int Status { get; }
    public string Code { get; }
    public string? RequestId { get; }
    public JsonElement? Details { get; }
    public TimeSpan? RetryAfter { get; }

    private static string? Text(JsonElement? error, string name) =>
        error is { } e && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>Client for the NoCall API. Create one and share it.</summary>
public sealed class NoCallClient : IDisposable
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly string _baseUrl;
    private readonly int _maxRetries;

    /// <param name="apiKey">Defaults to the NOCALL_API_KEY environment variable.</param>
    /// <param name="baseUrl">API address.</param>
    /// <param name="timeout">For each attempt. 30 seconds by default.</param>
    /// <param name="maxRetries">Extra attempts after a failure that can be retried.</param>
    public NoCallClient(string? apiKey = null, string baseUrl = "https://api.nocall.io", TimeSpan? timeout = null, int maxRetries = 2)
    {
        apiKey ??= Environment.GetEnvironmentVariable("NOCALL_API_KEY");
        if (string.IsNullOrEmpty(apiKey)) throw new ArgumentException("Pass an API key or set NOCALL_API_KEY", nameof(apiKey));
        _apiKey = apiKey;
        _baseUrl = baseUrl.TrimEnd('/');
        _maxRetries = maxRetries;
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>Runs any tool, for example <c>CallAsync("sms-check", new { message, country = "GB" })</c>.</summary>
    public async Task<NoCallResponse> CallAsync(string tool, object? input = null, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        if (!Regex.IsMatch(tool, @"\A[a-z0-9-]+\z")) throw new ArgumentException($"Invalid tool: {tool}", nameof(tool));
        var response = await RequestAsync(HttpMethod.Post, $"/v2/{tool}", input ?? new { }, idempotencyKey, cancellationToken).ConfigureAwait(false);
        return response with { Result = response.Result.GetProperty("result") };
    }

    /// <summary>Who is calling: risk, reports and verified business of a number.</summary>
    public Task<NoCallResponse> WhoCallsAsync(string phone, string? country = null, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        CallAsync("who-calls", new BulkInput(phone, country), idempotencyKey, cancellationToken);

    /// <summary>Up to 50 numbers in one request. Each item has its own data or error.</summary>
    public Task<NoCallResponse> BulkAsync(string product, IEnumerable<BulkInput> inputs, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        RequestAsync(HttpMethod.Post, "/v1/data/bulk-lookups", new { product, inputs }, idempotencyKey, cancellationToken);

    /// <summary>Credits and key status. Free.</summary>
    public Task<NoCallResponse> AccountAsync(CancellationToken cancellationToken = default) =>
        RequestAsync(HttpMethod.Get, "/v1/data/account", null, null, cancellationToken);

    public void Dispose() => _http.Dispose();

    private async Task<NoCallResponse> RequestAsync(HttpMethod method, string path, object? body, string? idempotencyKey, CancellationToken cancellationToken)
    {
        // The key stays the same in every retry, so a lookup is never charged twice.
        var key = idempotencyKey ?? Guid.NewGuid().ToString();
        var json = body is null ? null : JsonSerializer.Serialize(body, Json);
        for (var attempt = 0; ; attempt++)
        {
            var wait = TimeSpan.FromSeconds(0.5 * Math.Pow(2, attempt));
            try
            {
                using var request = new HttpRequestMessage(method, _baseUrl + path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.UserAgent.ParseAdd("nocall-dotnet/0.1.0");
                if (json is not null)
                {
                    request.Headers.Add("Idempotency-Key", key);
                    request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                }
                using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var answer = Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                if (response.IsSuccessStatusCode && answer is { } ok && ok.TryGetProperty("data", out var data))
                    return new NoCallResponse(data, ok.TryGetProperty("meta", out var meta) ? meta : default);
                var status = (int)response.StatusCode;
                var retryAfter = response.Headers.RetryAfter?.Delta;
                var retryable = status >= 500 || (status is 409 or 429 && retryAfter is not null);
                wait = retryAfter ?? wait;
                if (!retryable || attempt >= _maxRetries || wait > MaxWait)
                    throw new NoCallException(status, answer is { } e && e.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object ? error : null, retryAfter);
            }
            catch (Exception e) when (attempt < _maxRetries && !cancellationToken.IsCancellationRequested
                && (e is HttpRequestException or IOException or TaskCanceledException))
            {
            }
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        }
    }

    private static JsonElement? Parse(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
