using System.Security.Cryptography;

namespace Synthetic.Common;

public static class CorrelationHeaders
{
    public const string TraceId = "X-Trace-Id";
    public const string SpanId = "X-Span-Id";
    public const string ParentSpanId = "X-Parent-Span-Id";
    public const string RequestId = "X-Request-Id";
    public const string TenantId = "X-Tenant-Id";
    public const string Region = "X-Region";
    public const string EventTs = "X-Event-Ts";
}

public sealed record CorrelationState(
    string? TraceId,
    string? SpanId,
    string? ParentSpanId,
    string? RequestId,
    string? TenantId,
    string? Region,
    DateTimeOffset? EventTs);

public static class CorrelationContext
{
    private static readonly AsyncLocal<CorrelationState?> CurrentState = new();

    public static CorrelationState? Current => CurrentState.Value;

    public static IDisposable Begin(
        string? traceId = null,
        string? parentSpanId = null,
        string? requestId = null,
        string? tenantId = null,
        string? region = null,
        DateTimeOffset? eventTs = null)
    {
        var previous = CurrentState.Value;
        var resolvedTrace = Moculi.MoculiTrace.Normalize(traceId) ?? previous?.TraceId ?? Moculi.MoculiTrace.NewTraceId();
        var resolvedSpan = Moculi.MoculiTrace.NewSpanId();
        var resolvedRequest = string.IsNullOrWhiteSpace(requestId)
            ? previous?.RequestId ?? NewRequestId()
            : requestId.Trim();

        var next = new CorrelationState(
            TraceId: resolvedTrace,
            SpanId: resolvedSpan,
            ParentSpanId: string.IsNullOrWhiteSpace(parentSpanId) ? previous?.SpanId : parentSpanId.Trim(),
            RequestId: resolvedRequest,
            TenantId: string.IsNullOrWhiteSpace(tenantId) ? previous?.TenantId : tenantId.Trim(),
            Region: string.IsNullOrWhiteSpace(region) ? previous?.Region : region.Trim(),
            EventTs: eventTs ?? previous?.EventTs);

        CurrentState.Value = next;
        return new Scope(previous);
    }

    public static void SetTenantAndRegion(string? tenantId, string? region)
    {
        var cur = CurrentState.Value;
        if (cur is null) return;
        CurrentState.Value = cur with
        {
            TenantId = string.IsNullOrWhiteSpace(tenantId) ? cur.TenantId : tenantId.Trim(),
            Region = string.IsNullOrWhiteSpace(region) ? cur.Region : region.Trim(),
        };
    }

    public static void SetEventTs(DateTimeOffset eventTs)
    {
        var cur = CurrentState.Value;
        if (cur is null) return;
        CurrentState.Value = cur with { EventTs = eventTs };
    }

    public static string NewRequestId() => "req_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    private sealed class Scope(CorrelationState? previous) : IDisposable
    {
        public void Dispose() => CurrentState.Value = previous;
    }
}
