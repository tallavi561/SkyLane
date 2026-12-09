using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Moculi;

/// <summary>Which requests the request log leaves out, and whether it records the client IP.</summary>
public sealed class MoculiRequestLoggingOptions
{
    /// <summary>Paths not logged (health checks only add noise). Matched as a prefix, ignoring case.</summary>
    public IList<string> SkipPaths { get; set; } = new List<string> { "/health", "/healthz", "/ready", "/live", "/metrics" };

    /// <summary>Send the client IP with each request log. It is personal data: on only where the team needs it. Default false.</summary>
    public bool IncludeClientIp { get; set; }
}

/// <summary>
/// One log per request, the way the Moculi SKILL describes it: <c>POST /checkout 200 142ms</c>,
/// INFO for 2xx/3xx, WARN for 4xx (the caller's mistake), ERROR for 5xx and unhandled exceptions.
/// Continues the caller's X-Trace-Id (or starts a trace), so every log written while handling the
/// request carries it, and returns it in the response.
/// </summary>
public sealed class MoculiRequestLoggingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly MoculiReporter _reporter;
    private readonly MoculiRequestLoggingOptions _options;

    /// <summary>Created by <see cref="MoculiApplicationBuilderExtensions.UseMoculi"/>.</summary>
    public MoculiRequestLoggingMiddleware(RequestDelegate next, MoculiReporter reporter, MoculiRequestLoggingOptions options)
    {
        _next = next;
        _reporter = reporter;
        _options = options;
    }

    /// <summary>Handles one request.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "/";
        if (_options.SkipPaths.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
        {
            await _next(context);
            return;
        }

        string? incoming = context.Request.Headers[MoculiTrace.Header].FirstOrDefault();
        if (MoculiTrace.Normalize(incoming) == null && Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity)
            incoming = activity.TraceId.ToHexString(); // one id with OpenTelemetry when it is there
        using var trace = MoculiTrace.Begin(incoming);
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[MoculiTrace.Header] = MoculiTrace.TraceId;
            return Task.CompletedTask;
        });

        long started = Stopwatch.GetTimestamp();
        Exception? failure = null;
        try
        {
            await _next(context);
        }
        catch (Exception e)
        {
            failure = e;
            throw;
        }
        finally
        {
            int status = failure != null && !context.Response.HasStarted ? 500 : context.Response.StatusCode;
            var ms = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var level = failure != null || status >= 500 ? MoculiLevel.Error : status >= 400 ? MoculiLevel.Warn : MoculiLevel.Info;
            var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
            var attributes = new List<KeyValuePair<string, object?>>
            {
                new("http.method", context.Request.Method),
                new("http.status_code", status),
                new("http.duration_ms", ms),
            };
            if (route != null) attributes.Add(new("http.route", "/" + route.TrimStart('/')));
            _reporter.Log(level, context.Request.Method + " " + path + " " + status + " " + ms + "ms", attributes, failure,
                _options.IncludeClientIp ? context.Connection.RemoteIpAddress?.ToString() : null);
        }
    }
}

/// <summary>Adds Moculi to an ASP.NET Core app.</summary>
public static class MoculiApplicationBuilderExtensions
{
    /// <summary>Logs every request to Moculi and keeps its trace id (place it early, before routing's endpoints).</summary>
    public static IApplicationBuilder UseMoculi(this IApplicationBuilder app, Action<MoculiRequestLoggingOptions>? configure = null)
    {
        var options = new MoculiRequestLoggingOptions();
        configure?.Invoke(options);
        return app.UseMiddleware<MoculiRequestLoggingMiddleware>(options);
    }

    /// <summary>
    /// Passes the current trace id (X-Trace-Id) on every request made by an HttpClient from
    /// IHttpClientFactory, so the services this one calls continue the same trace.
    /// </summary>
    public static IServiceCollection AddMoculiTracePropagation(this IServiceCollection services)
    {
        services.AddTransient<MoculiTraceHandler>();
        services.ConfigureHttpClientDefaults(builder => builder.AddHttpMessageHandler<MoculiTraceHandler>());
        return services;
    }
}
