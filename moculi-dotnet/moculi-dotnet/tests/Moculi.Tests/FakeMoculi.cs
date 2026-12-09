using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Moculi.Tests;

/// <summary>One request the client made, with its body already un-gzipped.</summary>
public sealed record SeenRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, string Body, DateTime At)
{
    public JsonElement Json => JsonDocument.Parse(Body).RootElement;

    public IReadOnlyList<JsonElement> Logs => Path.EndsWith("/batch")
        ? Json.GetProperty("logs").EnumerateArray().ToList()
        : new[] { Json };
}

/// <summary>A stand-in for the Moculi gateway: records what arrives and answers what the test scripts.</summary>
public sealed class FakeMoculi : HttpMessageHandler
{
    private readonly ConcurrentQueue<SeenRequest> _seen = new();

    /// <summary>The answer to each request; by default 202 for logs and heartbeats.</summary>
    public Func<SeenRequest, HttpResponseMessage> Respond { get; set; } = Accepted;

    public IReadOnlyList<SeenRequest> Requests => _seen.ToList();
    public IReadOnlyList<SeenRequest> LogRequests => Requests.Where(r => r.Path.Contains("/logs")).ToList();
    public IReadOnlyList<SeenRequest> Heartbeats => Requests.Where(r => r.Path.EndsWith("/process/heartbeat")).ToList();
    public IReadOnlyList<JsonElement> AllLogs => LogRequests.SelectMany(r => r.Logs).ToList();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers) headers[h.Key] = string.Join(",", h.Value);
        string body = "";
        if (request.Content != null)
        {
            foreach (var h in request.Content.Headers) headers[h.Key] = string.Join(",", h.Value);
            var bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            if (request.Content.Headers.ContentEncoding.Contains("gzip"))
            {
                using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
                using var plain = new MemoryStream();
                await gzip.CopyToAsync(plain, cancellationToken);
                bytes = plain.ToArray();
            }
            body = Encoding.UTF8.GetString(bytes);
        }
        var seen = new SeenRequest(request.Method.Method, request.RequestUri!.AbsolutePath, headers, body, DateTime.UtcNow);
        _seen.Enqueue(seen);
        return Respond(seen);
    }

    public static HttpResponseMessage Accepted(SeenRequest request)
    {
        if (request.Path.EndsWith("/logs/batch"))
            return Status(HttpStatusCode.Accepted, "{\"accepted\":" + request.Logs.Count + ",\"rejected\":[]}");
        return Status(HttpStatusCode.Accepted, "{}");
    }

    public static HttpResponseMessage Status(HttpStatusCode status, string json = "{}", TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (retryAfter != null) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter.Value);
        return response;
    }
}

public static class TestOptions
{
    public static MoculiOptions For(FakeMoculi fake, Action<MoculiOptions>? configure = null)
    {
        var options = new MoculiOptions
        {
            ServiceName = "payments-api",
            Url = "https://moculi.test/",
            ApiKey = "msk_test",
            HttpHandler = fake,
            Linger = TimeSpan.FromMilliseconds(20),
            HeartbeatInterval = TimeSpan.FromHours(1), // tests send heartbeats themselves
            Diagnostics = _ => { },
        };
        configure?.Invoke(options);
        return options;
    }

    public static async Task<MoculiReporter> ConnectedReporter(FakeMoculi fake, Action<MoculiOptions>? configure = null)
    {
        var reporter = new MoculiClient(For(fake, configure)).Reporter();
        await reporter.ConnectAsync();
        return reporter;
    }

    public static async Task Eventually(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met in time");
            await Task.Delay(10);
        }
    }
}
