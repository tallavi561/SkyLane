using System.Globalization;
using Serilog;
using Serilog.Configuration;
using Serilog.Core;
using Serilog.Events;

namespace Moculi;

/// <summary>Sends Serilog events to Moculi. The reporter must be connected (or use it through AddMoculi).</summary>
public sealed class MoculiSink : ILogEventSink
{
    private readonly MoculiReporter _reporter;

    /// <summary>Creates the sink over <paramref name="reporter"/>.</summary>
    public MoculiSink(MoculiReporter reporter) => _reporter = reporter;

    /// <summary>Serilog's levels in Moculi's terms.</summary>
    public static MoculiLevel ToMoculi(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose => MoculiLevel.Trace,
        LogEventLevel.Debug => MoculiLevel.Debug,
        LogEventLevel.Information => MoculiLevel.Info,
        LogEventLevel.Warning => MoculiLevel.Warn,
        LogEventLevel.Error => MoculiLevel.Error,
        _ => MoculiLevel.Fatal,
    };

    /// <inheritdoc />
    public void Emit(LogEvent logEvent)
    {
        if (logEvent.Properties.TryGetValue("SourceContext", out var source) && source is ScalarValue { Value: string context }
            && context.StartsWith(MoculiReporter.SdkCategory, StringComparison.Ordinal))
            return; // never log our own sending

        var attributes = new List<KeyValuePair<string, object?>>(logEvent.Properties.Count);
        foreach (var (name, value) in logEvent.Properties)
            attributes.Add(new(name, value is ScalarValue scalar ? scalar.Value : value.ToString()));

        _reporter.Log(ToMoculi(logEvent.Level), logEvent.RenderMessage(CultureInfo.InvariantCulture), attributes, logEvent.Exception);
    }
}

/// <summary>Adds the Moculi sink to a Serilog configuration.</summary>
public static class MoculiSinkExtensions
{
    /// <summary><c>.WriteTo.Moculi(reporter)</c>: events at <paramref name="minimumLevel"/> and up go to Moculi.</summary>
    public static LoggerConfiguration Moculi(this LoggerSinkConfiguration sinkConfiguration, MoculiReporter reporter,
        LogEventLevel minimumLevel = LogEventLevel.Information)
        => sinkConfiguration.Sink(new MoculiSink(reporter), minimumLevel);
}
