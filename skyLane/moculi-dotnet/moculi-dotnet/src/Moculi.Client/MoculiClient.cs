namespace Moculi;

/// <summary>
/// The entry point (kafkajs: <c>new Kafka(...)</c>). Holds the configuration; <see cref="Reporter"/>
/// gives the object that sends.
/// <code>
/// var moculi = new MoculiClient(new MoculiOptions { ServiceName = "payments-api" });
/// var reporter = moculi.Reporter();
/// await reporter.ConnectAsync();
/// reporter.Info("POST /checkout 200 142ms");
/// await reporter.DisconnectAsync();
/// </code>
/// </summary>
public sealed class MoculiClient
{
    private readonly Lazy<MoculiReporter> _reporter;

    /// <summary>Checks the options (throws <see cref="ArgumentException"/> when they can't work).</summary>
    public MoculiClient(MoculiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options.Resolved();
        _reporter = new Lazy<MoculiReporter>(() => new MoculiReporter(Options));
    }

    /// <summary>The options in effect (with MOCULI_URL and MOCULI_API_KEY filled in).</summary>
    internal MoculiOptions Options { get; }

    /// <summary>False when no API key is set: nothing will be sent.</summary>
    public bool Enabled => Options.ApiKey != null;

    /// <summary>
    /// This service's reporter. Always the same one per client: one service sends one stream of
    /// heartbeats.
    /// </summary>
    public MoculiReporter Reporter() => _reporter.Value;
}
