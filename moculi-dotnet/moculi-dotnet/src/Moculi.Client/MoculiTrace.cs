using System.Diagnostics;
using System.Security.Cryptography;

namespace Moculi;

/// <summary>
/// The trace of the work in progress: every log written inside <see cref="Begin"/> carries its
/// trace id and span id, without passing them around. Flows across await, like AsyncLocal.
/// </summary>
public static class MoculiTrace
{
    /// <summary>The header Moculi services pass trace ids in (HTTP and message headers alike).</summary>
    public const string Header = "X-Trace-Id";

    private static readonly AsyncLocal<Scope?> CurrentScope = new();

    /// <summary>The current trace id, or null outside a trace.</summary>
    public static string? TraceId => CurrentScope.Value?.TraceId;

    /// <summary>The current span id, or null outside a trace.</summary>
    public static string? SpanId => CurrentScope.Value?.SpanId;

    /// <summary>
    /// Starts this service's part of a trace: continues <paramref name="traceId"/> when the caller
    /// sent one (from the X-Trace-Id header), otherwise starts a new one. A fresh span id is made
    /// either way. Dispose the result when the work ends.
    /// </summary>
    public static IDisposable Begin(string? traceId = null)
    {
        var scope = new Scope(Normalize(traceId) ?? NewTraceId(), NewSpanId(), CurrentScope.Value);
        CurrentScope.Value = scope;
        return scope;
    }

    /// <summary>A new random trace id (32 hex characters).</summary>
    public static string NewTraceId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>A new random span id (16 hex characters).</summary>
    public static string NewSpanId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    /// <summary>The ids a log written now should carry: the Moculi trace first, else OpenTelemetry's Activity.</summary>
    internal static (string? TraceId, string? SpanId) Current(bool useActivity)
    {
        var scope = CurrentScope.Value;
        if (scope != null) return (scope.TraceId, scope.SpanId);
        if (useActivity && Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity)
            return (activity.TraceId.ToHexString(), activity.SpanId.ToHexString());
        return (null, null);
    }

    /// <summary>A trace id taken from outside (a header): trimmed; null unless 1-128 printable ASCII characters.</summary>
    public static string? Normalize(string? traceId)
    {
        if (string.IsNullOrWhiteSpace(traceId)) return null;
        var t = traceId.Trim();
        if (t.Length > 128) return null;
        foreach (var c in t)
            if (c < 0x21 || c > 0x7e) return null;
        return t;
    }

    private sealed class Scope(string traceId, string spanId, Scope? parent) : IDisposable
    {
        public string TraceId { get; } = traceId;
        public string SpanId { get; } = spanId;

        public void Dispose()
        {
            if (CurrentScope.Value == this) CurrentScope.Value = parent;
        }
    }
}

/// <summary>
/// Puts the current trace id on every outgoing HttpClient request (X-Trace-Id), so the service
/// that receives it continues the same trace. Add it to the HttpClients that call your services.
/// </summary>
public sealed class MoculiTraceHandler : DelegatingHandler
{
    /// <summary>Creates the handler (for IHttpClientFactory).</summary>
    public MoculiTraceHandler() { }

    /// <summary>Creates the handler around <paramref name="inner"/>.</summary>
    public MoculiTraceHandler(HttpMessageHandler inner) : base(inner) { }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var traceId = MoculiTrace.TraceId;
        if (traceId != null && !request.Headers.Contains(MoculiTrace.Header))
            request.Headers.TryAddWithoutValidation(MoculiTrace.Header, traceId);
        return base.SendAsync(request, cancellationToken);
    }
}
