using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Moculi.Internal;

/// <summary>What happened to a batch Moculi answered: the logs to send again (its queue was full), and the ones it refused.</summary>
internal sealed record BatchOutcome(int Accepted, IReadOnlyList<MoculiLog> Retry, int Refused, string? FirstRefusal);

/// <summary>
/// The HTTP side: one HttpClient, the stable /api/v1 paths, gzip, and Moculi's answers turned into
/// typed exceptions. Its own requests are never logged or traced (no IHttpClientFactory logging,
/// no trace headers), so sending a log never produces another one.
/// </summary>
internal sealed class MoculiTransport : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _base;
    private readonly string _serviceName;
    private readonly bool _compress;
    private volatile bool _batchUnsupported;

    public MoculiTransport(MoculiOptions options)
    {
        HttpMessageHandler handler = options.HttpHandler ?? new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ActivityHeadersPropagator = DistributedContextPropagator.CreateNoOutputPropagator(),
            AutomaticDecompression = DecompressionMethods.GZip,
        };
        _http = new HttpClient(handler, disposeHandler: options.HttpHandler == null) { Timeout = options.RequestTimeout };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("X-Api-Key", options.ApiKey);
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("moculi-dotnet", typeof(MoculiTransport).Assembly.GetName().Version?.ToString(3) ?? "0"));
        _base = options.Url!.TrimEnd('/');
        _serviceName = options.ServiceName;
        _compress = options.Compress;
    }

    /// <summary>True once the server said it has no batch endpoint (an older Moculi); logs then go one by one.</summary>
    public bool BatchUnsupported => _batchUnsupported;

    public async Task<BatchOutcome> SendLogsAsync(IReadOnlyList<MoculiLog> logs, CancellationToken ct)
    {
        if (!_batchUnsupported)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _base + "/api/v1/logs/batch") { Content = BatchContent(logs) };
            using var response = await SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                _batchUnsupported = true; // fall through to one request per log
            }
            else
            {
                await ThrowUnlessSuccessAsync(response, ct).ConfigureAwait(false);
                return await ReadOutcomeAsync(response, logs, ct).ConfigureAwait(false);
            }
        }
        return await SendOneByOneAsync(logs, ct).ConfigureAwait(false);
    }

    private async Task<BatchOutcome> SendOneByOneAsync(IReadOnlyList<MoculiLog> logs, CancellationToken ct)
    {
        int accepted = 0, refused = 0;
        string? firstRefusal = null;
        for (int i = 0; i < logs.Count; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _base + "/api/v1/logs") { Content = Json(w => logs[i].WriteJson(w, _serviceName)) };
            using var response = await SendAsync(request, ct).ConfigureAwait(false);
            try
            {
                await ThrowUnlessSuccessAsync(response, ct).ConfigureAwait(false);
                accepted++;
            }
            catch (MoculiValidationException e) when (e.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge)
            {
                refused++;
                firstRefusal ??= e.Message;
            }
            catch (MoculiException) when (accepted > 0 || refused > 0)
            {
                // Partway: what is left goes back for another try; what went is not sent twice.
                return new BatchOutcome(accepted, logs.Skip(i).ToList(), refused, firstRefusal);
            }
        }
        return new BatchOutcome(accepted, Array.Empty<MoculiLog>(), refused, firstRefusal);
    }

    public async Task SendHeartbeatAsync(Action<Utf8JsonWriter> body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _base + "/api/v1/process/heartbeat") { Content = Json(body) };
        using var response = await SendAsync(request, ct).ConfigureAwait(false);
        await ThrowUnlessSuccessAsync(response, ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // Our own call must not become a span of whatever trace the app is in.
        var activity = Activity.Current;
        Activity.Current = null;
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            throw new MoculiUnavailableException("Moculi could not be reached: " + e.Message, null, e);
        }
        finally
        {
            Activity.Current = activity;
        }
    }

    private static async Task ThrowUnlessSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var status = response.StatusCode;
        string detail = await DetailAsync(response, ct).ConfigureAwait(false);
        switch ((int)status)
        {
            case 401:
                throw new MoculiAuthException("Moculi refused the API key (missing, unknown or revoked)" + detail);
            case 429:
            case 503:
                throw new MoculiRateLimitedException("Moculi asked to slow down (" + (int)status + ")" + detail, status, RetryAfter(response));
            case 400:
            case 403:
            case 413:
            case 415:
                throw new MoculiValidationException("Moculi refused the request (" + (int)status + ")" + detail, status);
            default:
                throw new MoculiUnavailableException("Moculi answered " + (int)status + detail, status);
        }
    }

    private static TimeSpan RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta) return Clamp(delta);
        if (header?.Date is { } date) return Clamp(date - DateTimeOffset.UtcNow);
        return TimeSpan.FromSeconds(1);

        static TimeSpan Clamp(TimeSpan t) => t < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : t > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : t;
    }

    private static async Task<string> DetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return "";
            using var doc = JsonDocument.Parse(text);
            foreach (var name in new[] { "detail", "message" })
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
                    return ": " + v.GetString();
        }
        catch (Exception e) when (e is JsonException or HttpRequestException or IOException)
        {
        }
        return "";
    }

    private static async Task<BatchOutcome> ReadOutcomeAsync(HttpResponseMessage response, IReadOnlyList<MoculiLog> logs, CancellationToken ct)
    {
        var retry = new List<MoculiLog>();
        int refused = 0;
        string? firstRefusal = null;
        int accepted = logs.Count;
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("accepted", out var a) && a.TryGetInt32(out var n)) accepted = n;
            if (doc.RootElement.TryGetProperty("rejected", out var rejected) && rejected.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in rejected.EnumerateArray())
                {
                    if (!r.TryGetProperty("index", out var idx) || !idx.TryGetInt32(out var i) || i < 0 || i >= logs.Count) continue;
                    int status = r.TryGetProperty("status", out var s) && s.TryGetInt32(out var st) ? st : 400;
                    if (status == 503 || status == 429)
                    {
                        retry.Add(logs[i]);
                    }
                    else
                    {
                        refused++;
                        firstRefusal ??= r.TryGetProperty("message", out var m) ? m.GetString() : null;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // 202 without a readable body: everything was taken.
        }
        return new BatchOutcome(accepted, retry, refused, firstRefusal);
    }

    private HttpContent BatchContent(IReadOnlyList<MoculiLog> logs)
    {
        var buffer = new ArrayBufferWriter<byte>(Math.Min(1 << 20, 256 * logs.Count + 64));
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteStartArray("logs");
            foreach (var log in logs) log.WriteJson(w, _serviceName);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        if (!_compress) return Bytes(buffer.WrittenMemory.ToArray(), null);

        using var compressed = new MemoryStream(buffer.WrittenCount / 4 + 64);
        using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(buffer.WrittenSpan);
        }
        return Bytes(compressed.ToArray(), "gzip");
    }

    private static HttpContent Json(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buffer)) write(w);
        return Bytes(buffer.WrittenMemory.ToArray(), null);
    }

    private static HttpContent Bytes(byte[] body, string? encoding)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        if (encoding != null) content.Headers.ContentEncoding.Add(encoding);
        return content;
    }

    public void Dispose() => _http.Dispose();
}
