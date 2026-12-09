using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Moculi;

/// <summary>Registers Moculi in a .NET host.</summary>
public static class MoculiServiceCollectionExtensions
{
    /// <summary>
    /// Adds the <see cref="MoculiClient"/> and its <see cref="MoculiReporter"/> as singletons, and
    /// connects and disconnects the reporter with the host. Options come from the "Moculi"
    /// configuration section, then <paramref name="configure"/>; Url and ApiKey fall back to
    /// MOCULI_URL and MOCULI_API_KEY, and ServiceName to MOCULI_SERVICE_NAME.
    /// </summary>
    public static IServiceCollection AddMoculi(this IServiceCollection services, Action<MoculiOptions>? configure = null)
    {
        services.AddOptions<MoculiOptions>()
            .Configure<IServiceProvider>((options, provider) =>
            {
                provider.GetService<IConfiguration>()?.GetSection("Moculi").Bind(options);
                if (string.IsNullOrWhiteSpace(options.ServiceName))
                    options.ServiceName = Environment.GetEnvironmentVariable("MOCULI_SERVICE_NAME") ?? "";
                configure?.Invoke(options);
            });
        services.TryAddSingleton(provider => new MoculiClient(provider.GetRequiredService<IOptions<MoculiOptions>>().Value));
        services.TryAddSingleton(provider => provider.GetRequiredService<MoculiClient>().Reporter());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, MoculiHostedService>());
        return services;
    }

    /// <summary>
    /// Sends ILogger output to Moculi (Information and up by default), and registers Moculi with
    /// <see cref="AddMoculi(IServiceCollection, Action{MoculiOptions})"/> if that wasn't done yet.
    /// </summary>
    public static ILoggingBuilder AddMoculi(this ILoggingBuilder logging, Action<MoculiOptions>? configure = null,
        LogLevel minimum = LogLevel.Information)
    {
        logging.Services.AddMoculi(configure);
        logging.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, MoculiLoggerProvider>(
            provider => new MoculiLoggerProvider(provider.GetRequiredService<MoculiReporter>(), minimum)));
        return logging;
    }
}

/// <summary>Connects the reporter when the host starts and sends what is left when it stops.</summary>
internal sealed class MoculiHostedService(MoculiReporter reporter) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => reporter.ConnectAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => reporter.DisconnectAsync(TimeSpan.FromSeconds(5));
}
