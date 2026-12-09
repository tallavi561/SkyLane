using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Moculi;

/// <summary>One log, as it is queued and sent. Built by <see cref="MoculiReporter"/>.</summary>
public sealed class MoculiLog
{
    internal const int MaxAttributes = 50;
    internal const int MaxAttributeKey = 64;
    internal const int MaxAttributeValueBytes = 1024;
    internal const int MaxMessageChars = 32_768;

    /// <summary>The level.</summary>
    public MoculiLevel Level { get; }
    /// <summary>The message (cut on the way, as the server would).</summary>
    public string Message { get; }
    /// <summary>When it was written.</summary>
    public DateTimeOffset Timestamp { get; }
    /// <summary>The trace id, if any.</summary>
    public string? TraceId { get; }
    /// <summary>The span id, if any.</summary>
    public string? SpanId { get; }
    /// <summary>The client IP, if any.</summary>
    public string? Ip { get; }
    /// <summary>Context such as http.route; already within Moculi's limits.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Attributes { get; }

    internal MoculiLog(MoculiLevel level, string message, DateTimeOffset timestamp, string? traceId, string? spanId,
        string? ip, IEnumerable<KeyValuePair<string, object?>>? attributes)
    {
        Level = level;
        Message = Cap(string.IsNullOrEmpty(message) ? "(empty)" : message);
        Timestamp = timestamp;
        TraceId = MoculiTrace.Normalize(traceId);
        SpanId = MoculiTrace.Normalize(spanId);
        Ip = string.IsNullOrWhiteSpace(ip) || ip.Length > 64 ? null : ip;
        Attributes = Limit(attributes);
    }

    /// <summary>The server cuts at 32,768 characters anyway; cutting here saves the bytes.</summary>
    private static string Cap(string message)
    {
        if (message.Length <= MaxMessageChars) return message;
        int cut = MaxMessageChars;
        if (char.IsHighSurrogate(message[cut - 1])) cut--;
        return message[..cut] + "\n... [truncated by Moculi: " + (message.Length - cut) + " more characters]";
    }

    /// <summary>
    /// The server refuses the whole log when an attribute breaks a limit, so this keeps it inside:
    /// at most 50, keys 1-64 characters, values cut to 1 KB, nulls left out.
    /// </summary>
    private static IReadOnlyList<KeyValuePair<string, string>> Limit(IEnumerable<KeyValuePair<string, object?>>? attributes)
    {
        if (attributes == null) return Array.Empty<KeyValuePair<string, string>>();
        var list = new List<KeyValuePair<string, string>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value) in attributes)
        {
            if (list.Count == MaxAttributes) break;
            if (string.IsNullOrEmpty(key) || key.Length > MaxAttributeKey || value == null || !seen.Add(key)) continue;
            var text = value switch
            {
                string s => s,
                bool b => b ? "true" : "false",
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString() ?? "",
            };
            list.Add(new(key, CutUtf8(text, MaxAttributeValueBytes)));
        }
        return list;
    }

    private static string CutUtf8(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        int chars = Math.Min(text.Length, maxBytes);
        while (chars > 0 && Encoding.UTF8.GetByteCount(text.AsSpan(0, chars)) > maxBytes) chars--;
        if (chars > 0 && char.IsHighSurrogate(text[chars - 1])) chars--;
        return text[..chars];
    }

    internal void WriteJson(Utf8JsonWriter w, string serviceName)
    {
        w.WriteStartObject();
        w.WriteString("serviceName", serviceName);
        w.WriteNumber("logLevel", (int)Level);
        w.WriteString("rawMessage", Message);
        w.WriteString("timestamp", Timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        if (TraceId != null) w.WriteString("traceId", TraceId);
        if (SpanId != null) w.WriteString("spanId", SpanId);
        if (Ip != null) w.WriteString("ip", Ip);
        if (Attributes.Count > 0)
        {
            w.WriteStartObject("attributes");
            foreach (var (k, v) in Attributes) w.WriteString(k, v);
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    /// <summary>A rough size of the JSON, to keep each batch well under the server's limits.</summary>
    internal int EstimatedBytes()
    {
        int size = 160 + Message.Length * 2;
        foreach (var (k, v) in Attributes) size += k.Length + v.Length * 2 + 8;
        return size;
    }
}
