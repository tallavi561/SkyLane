using Microsoft.Extensions.Logging;

namespace Moculi;

/// <summary>
/// Sends what is written through ILogger to Moculi. The SDK's own category (Moculi.Sdk) is left
/// out, so sending a log never produces another one.
/// </summary>
[ProviderAlias("Moculi")]
public sealed class MoculiLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly MoculiReporter _reporter;
    private readonly LogLevel _minimum;
    private IExternalScopeProvider? _scopes;

    /// <summary>Creates the provider over <paramref name="reporter"/>; levels below <paramref name="minimum"/> are not sent.</summary>
    public MoculiLoggerProvider(MoculiReporter reporter, LogLevel minimum = LogLevel.Information)
    {
        _reporter = reporter;
        _minimum = minimum;
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) =>
        categoryName.StartsWith(MoculiReporter.SdkCategory, StringComparison.Ordinal)
            ? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance
            : new MoculiLogger(this, categoryName);

    /// <inheritdoc />
    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    /// <inheritdoc />
    public void Dispose() { }

    /// <summary>ILogger's levels in Moculi's terms. Critical is Fatal: it opens an incident at once.</summary>
    public static MoculiLevel ToMoculi(LogLevel level) => level switch
    {
        LogLevel.Trace => MoculiLevel.Trace,
        LogLevel.Debug => MoculiLevel.Debug,
        LogLevel.Information => MoculiLevel.Info,
        LogLevel.Warning => MoculiLevel.Warn,
        LogLevel.Error => MoculiLevel.Error,
        _ => MoculiLevel.Fatal,
    };

    private sealed class MoculiLogger(MoculiLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
            provider._scopes?.Push(state);

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel != LogLevel.None && logLevel >= provider._minimum && provider._reporter.Enabled;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var attributes = new List<KeyValuePair<string, object?>> { new("logger.category", category) };
            if (eventId.Id != 0) attributes.Add(new("event.id", eventId.Id));
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var pair in pairs)
                    if (pair.Key != "{OriginalFormat}") attributes.Add(pair);
            }
            provider._scopes?.ForEachScope((scope, list) =>
            {
                if (scope is IEnumerable<KeyValuePair<string, object?>> scopePairs) list.AddRange(scopePairs);
            }, attributes);

            provider._reporter.Log(ToMoculi(logLevel), formatter(state, exception), attributes, exception);
        }
    }
}
