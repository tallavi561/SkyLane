namespace Moculi;

/// <summary>
/// How a <see cref="MoculiClient"/> reaches Moculi and what it says about this service.
/// Only <see cref="ServiceName"/> is required; <see cref="Url"/> and <see cref="ApiKey"/> fall back
/// to the MOCULI_URL and MOCULI_API_KEY environment variables. Without an API key the client is
/// off: every call does nothing, so local runs, tests and CI never send anything.
/// </summary>
public sealed class MoculiOptions
{
    /// <summary>This service's name: its node in Moculi. The same in every environment, no replica number. At most 128 characters.</summary>
    public string ServiceName { get; set; } = "";

    /// <summary>The Moculi gateway, e.g. https://api.moculi.com. Defaults to MOCULI_URL.</summary>
    public string? Url { get; set; }

    /// <summary>The environment's API key (msk_...). Defaults to MOCULI_API_KEY. Never log it.</summary>
    public string? ApiKey { get; set; }

    /// <summary>One sentence on what the service does, shown on its node.</summary>
    public string? Description { get; set; }

    /// <summary>The services, databases and queues this one calls or sends messages to (arrows from this node).</summary>
    public IList<string> Calls { get; set; } = new List<string>();

    /// <summary>The OS process name, if useful.</summary>
    public string? ProcessName { get; set; }

    /// <summary>How long logs are gathered before they go out together (kafkajs: linger). Default 100 ms.</summary>
    public TimeSpan Linger { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Logs per request at most (the server takes up to 1,000). Default 500.</summary>
    public int MaxBatchSize { get; set; } = 500;

    /// <summary>Logs waiting in memory at most. When full, the oldest are dropped and counted. Default 10,000.</summary>
    public int QueueCapacity { get; set; } = 10_000;

    /// <summary>Batches in flight at the same time. Default 4.</summary>
    public int MaxInFlight { get; set; } = 4;

    /// <summary>Compress batches with gzip (logs shrink about tenfold). Default true.</summary>
    public bool Compress { get; set; } = true;

    /// <summary>Time between heartbeats; <see cref="TimeSpan.Zero"/> turns them off. Default 30 s.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Timeout of each call to Moculi. Default 10 s.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How often a failed batch (network, 5xx) is tried again before it is dropped. Default 5.</summary>
    public int MaxRetries { get; set; } = 5;

    /// <summary>Use the trace id of <see cref="System.Diagnostics.Activity.Current"/> (OpenTelemetry) when no Moculi trace is set. Default true.</summary>
    public bool UseActivityTraceIds { get; set; } = true;

    /// <summary>
    /// When true, <see cref="MoculiReporter.ConnectAsync"/> throws when Moculi refuses the key or
    /// can't be reached. Default false: a service must start even when Moculi is down.
    /// </summary>
    public bool FailFast { get; set; }

    /// <summary>
    /// Where the client reports its own problems (a bad key, dropped logs). Never sent to Moculi.
    /// Default: one line on standard error.
    /// </summary>
    public Action<string>? Diagnostics { get; set; }

    /// <summary>For proxies and tests: the handler the client's HttpClient uses.</summary>
    public HttpMessageHandler? HttpHandler { get; set; }

    internal MoculiOptions Resolved()
    {
        var copy = (MoculiOptions)MemberwiseClone();
        copy.Url = string.IsNullOrWhiteSpace(Url) ? Environment.GetEnvironmentVariable("MOCULI_URL") : Url;
        copy.ApiKey = string.IsNullOrWhiteSpace(ApiKey) ? Environment.GetEnvironmentVariable("MOCULI_API_KEY") : ApiKey;
        copy.ApiKey = string.IsNullOrWhiteSpace(copy.ApiKey) ? null : copy.ApiKey.Trim();
        copy.Calls = Calls.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct().ToList();
        copy.Diagnostics ??= message => Console.Error.WriteLine("[moculi] " + message);

        if (string.IsNullOrWhiteSpace(ServiceName) || ServiceName.Length > 128)
            throw new ArgumentException("ServiceName is required, at most 128 characters", nameof(ServiceName));
        if (copy.ApiKey != null && string.IsNullOrWhiteSpace(copy.Url))
            throw new ArgumentException("Url is required (or MOCULI_URL) when an API key is set", nameof(Url));
        if (copy.ApiKey != null && !Uri.TryCreate(copy.Url!.TrimEnd('/') + "/", UriKind.Absolute, out _))
            throw new ArgumentException("Url must be an absolute http(s) address", nameof(Url));
        if (MaxBatchSize is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(MaxBatchSize), "1-1000");
        if (QueueCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(QueueCapacity));
        if (MaxInFlight < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxInFlight));
        if (Linger < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(Linger));
        return copy;
    }
}
