using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moculi;

namespace Synthetic.Common;

public static class ServiceBootstrap
{
    public static WebApplicationBuilder CreateBuilder(
        string[] args,
        string system,
        string serviceName,
        string description,
        int defaultPort,
        IEnumerable<string>? calls = null,
        bool forwardLogsToMoculi = true)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            o.SerializerOptions.PropertyNameCaseInsensitive = true;
        });

        var port = int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var p) ? p : defaultPort;
        builder.WebHost.UseUrls($"http://localhost:{port}");

        builder.Logging.AddMoculi(o =>
        {
            o.ServiceName = serviceName;
            o.Description = description;
            o.Url = Environment.GetEnvironmentVariable("MOCULI_URL") is { Length: > 0 } u ? u : "https://api.moculi.com";
            if (calls is not null)
                o.Calls = calls.ToList();
        });

        builder.Services.AddMoculiTracePropagation();
        builder.Services.AddSyntheticCorrelation();
        builder.Services.AddSingleton(new StructuredLoggerOptions
        {
            System = system,
            Service = serviceName,
            ForwardToMoculi = forwardLogsToMoculi,
        });
        builder.Services.AddSingleton<StructuredLogger>();

        return builder;
    }

    public static WebApplication ConfigureApp(this WebApplication app, string system, string serviceName)
    {
        app.UseSyntheticCorrelation();
        app.UseMoculi(o =>
        {
            o.SkipPaths.Add("/ui/events");
            o.SkipPaths.Add("/ui/state");
            o.SkipPaths.Add("/internal/faults");
            o.SkipPaths.Add("/topics/");
        });

        app.MapGet("/health", () => Results.Ok(new
        {
            status = "ok",
            system,
            service = serviceName,
            ts = DateTimeOffset.UtcNow,
        }));

        return app;
    }
}
