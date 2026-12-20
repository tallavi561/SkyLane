using System.Text.Json;
using System.Text.Json.Serialization;
using Moculi;

namespace Synthetic.Common;

public sealed class StructuredLoggerOptions
{
    public string System { get; set; } = "";
    public string Service { get; set; } = "";
    public bool ForwardToMoculi { get; set; } = true;
}

/// <summary>
/// Writes unified JSON log lines to stdout according to code_artifact.md section 1:
/// ts, eventTs, level, system, service, traceId, spanId, parentSpanId, requestId, tenantId, region, msg.
/// Also optionally forwards logs to MoculiReporter when configured.
/// </summary>
public sealed class StructuredLogger(StructuredLoggerOptions options, MoculiReporter? moculi = null)
{
    private static readonly object WriteLock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public void Info(string msg, DateTimeOffset? eventTs = null, string? tenantId = null, string? region = null, Dictionary<string, object?>? extra = null) =>
        Write("INFO", MoculiLevel.Info, msg, eventTs, tenantId, region, extra);

    public void Warn(string msg, DateTimeOffset? eventTs = null, string? tenantId = null, string? region = null, Dictionary<string, object?>? extra = null) =>
        Write("WARN", MoculiLevel.Warn, msg, eventTs, tenantId, region, extra);

    public void Error(string msg, Exception? ex = null, DateTimeOffset? eventTs = null, string? tenantId = null, string? region = null, Dictionary<string, object?>? extra = null)
    {
        var fullExtra = extra is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(extra);
        if (ex is not null)
        {
            fullExtra["errorType"] = ex.GetType().Name;
            fullExtra["errorMessage"] = ex.Message;
        }
        Write("ERROR", MoculiLevel.Error, msg, eventTs, tenantId, region, fullExtra, ex);
    }

    public void Fatal(string msg, Exception? ex = null, DateTimeOffset? eventTs = null, string? tenantId = null, string? region = null, Dictionary<string, object?>? extra = null)
    {
        var fullExtra = extra is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(extra);
        if (ex is not null)
        {
            fullExtra["errorType"] = ex.GetType().Name;
            fullExtra["errorMessage"] = ex.Message;
        }
        Write("FATAL", MoculiLevel.Fatal, msg, eventTs, tenantId, region, fullExtra, ex);
    }

    private void Write(
        string level,
        MoculiLevel moculiLevel,
        string msg,
        DateTimeOffset? eventTs,
        string? tenantId,
        string? region,
        Dictionary<string, object?>? extra,
        Exception? ex = null)
    {
        var now = DateTimeOffset.UtcNow;
        var ctx = CorrelationContext.Current;
        var resolvedEventTs = eventTs ?? ctx?.EventTs ?? now;
        var resolvedTenant = tenantId ?? ctx?.TenantId ?? "global";
        var resolvedRegion = region ?? ctx?.Region ?? "il-central-1";
        var traceId = ctx?.TraceId ?? MoculiTrace.TraceId;
        var spanId = ctx?.SpanId ?? MoculiTrace.SpanId;
        var parentSpanId = ctx?.ParentSpanId;
        var requestId = ctx?.RequestId;

        var payload = new Dictionary<string, object?>(16)
        {
            ["ts"] = now.ToString("O"),
            ["eventTs"] = resolvedEventTs.ToString("O"),
            ["level"] = level,
            ["system"] = options.System,
            ["service"] = options.Service,
            ["traceId"] = traceId,
            ["spanId"] = spanId,
            ["parentSpanId"] = parentSpanId,
            ["requestId"] = requestId,
            ["tenantId"] = resolvedTenant,
            ["region"] = resolvedRegion,
            ["msg"] = msg,
        };

        if (extra is not null)
        {
            foreach (var (k, v) in extra)
            {
                if (!payload.ContainsKey(k))
                    payload[k] = v;
            }
        }

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        lock (WriteLock)
        {
            Console.WriteLine(json);
        }

        if (options.ForwardToMoculi && moculi is { Enabled: true })
        {
            var attrs = new Dictionary<string, object?>
            {
                ["system"] = options.System,
                ["tenantId"] = resolvedTenant,
                ["region"] = resolvedRegion,
                ["eventTs"] = resolvedEventTs.ToString("O"),
            };
            if (requestId is not null) attrs["requestId"] = requestId;
            if (parentSpanId is not null) attrs["parentSpanId"] = parentSpanId;
            if (extra is not null)
            {
                foreach (var (k, v) in extra.Take(20))
                    attrs[k] = v;
            }
            moculi.Log(moculiLevel, msg, attrs, ex);
        }
    }
}
