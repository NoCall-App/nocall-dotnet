using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace NoCall.Tests;

public sealed class ClientTests : IDisposable
{
    private const string Ok = """{"data":{"tool":"who-calls","result":{"found":true}},"meta":{"unitsCharged":1}}""";

    private readonly HttpListener _server = new();
    private readonly NoCallClient _client;
    private readonly Queue<(int Status, string? RetryAfter, string Body)> _answers = new();
    private readonly List<(string Line, string? Auth, string? Key, string Body)> _seen = [];

    public ClientTests()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();
        _server.Prefixes.Add(url);
        _server.Start();
        _client = new NoCallClient("test-key", url);
        _ = Task.Run(async () =>
        {
            while (_server.IsListening)
            {
                var context = await _server.GetContextAsync();
                var request = context.Request;
                using var reader = new StreamReader(request.InputStream);
                _seen.Add(($"{request.HttpMethod} {request.RawUrl}", request.Headers["Authorization"], request.Headers["Idempotency-Key"], await reader.ReadToEndAsync()));
                var (status, retryAfter, body) = _answers.Dequeue();
                context.Response.StatusCode = status;
                if (retryAfter is not null) context.Response.Headers["Retry-After"] = retryAfter;
                context.Response.Close(Encoding.UTF8.GetBytes(body), true);
            }
        });
    }

    public void Dispose()
    {
        _client.Dispose();
        _server.Close();
    }

    [Fact]
    public async Task SendsTheLookup()
    {
        _answers.Enqueue((200, null, Ok));
        var response = await _client.WhoCallsAsync("+12025550123", "US");
        Assert.True(response.Result.GetProperty("found").GetBoolean());
        Assert.Equal(1, response.Meta.GetProperty("unitsCharged").GetInt32());
        Assert.Equal(("POST /v2/who-calls", "Bearer test-key"), (_seen[0].Line, _seen[0].Auth));
        var body = JsonDocument.Parse(_seen[0].Body).RootElement;
        Assert.Equal(("+12025550123", "US"), (body.GetProperty("phone").GetString(), body.GetProperty("country").GetString()));
    }

    [Fact]
    public async Task RetryKeepsTheIdempotencyKey()
    {
        _answers.Enqueue((503, "0", """{"error":{"code":"tool_warming"}}"""));
        _answers.Enqueue((200, null, Ok));
        await _client.WhoCallsAsync("+12025550123");
        Assert.Equal(2, _seen.Count);
        Assert.Equal(36, _seen[0].Key!.Length);
        Assert.Equal(_seen[0].Key, _seen[1].Key);
        Assert.DoesNotContain("country", _seen[0].Body);
    }

    [Fact]
    public async Task ErrorsAreNotRetried()
    {
        _answers.Enqueue((422, null, """{"error":{"code":"invalid_phone","message":"Bad phone","requestId":"r2"}}"""));
        var error = await Assert.ThrowsAsync<NoCallException>(() => _client.WhoCallsAsync("x"));
        Assert.Equal((422, "invalid_phone", "r2", "Bad phone"), (error.Status, error.Code, error.RequestId, error.Message));
        _answers.Enqueue((429, "90000", """{"error":{"code":"quota_exceeded"}}"""));
        error = await Assert.ThrowsAsync<NoCallException>(() => _client.WhoCallsAsync("x"));
        Assert.Equal(TimeSpan.FromSeconds(90000), error.RetryAfter);
        Assert.Equal(2, _seen.Count);
    }

    [Fact]
    public async Task BulkAccountAndToolNames()
    {
        _answers.Enqueue((200, null, """{"data":{"items":[]},"meta":{}}"""));
        _answers.Enqueue((200, null, """{"data":{"key":{}},"meta":{}}"""));
        Assert.Equal("""{"items":[]}""", (await _client.BulkAsync("phone-risk", [new BulkInput("+12025550123")])).Result.GetRawText());
        Assert.Equal("""{"key":{}}""", (await _client.AccountAsync()).Result.GetRawText());
        Assert.Equal("""{"product":"phone-risk","inputs":[{"phone":"+12025550123"}]}""", _seen[0].Body.Replace("\\u002B", "+"));
        Assert.Equal(["POST /v1/data/bulk-lookups", "GET /v1/data/account"], _seen.Select(r => r.Line));
        await Assert.ThrowsAsync<ArgumentException>(() => _client.CallAsync("../v1/data/account"));
    }
}
