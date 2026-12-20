using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Synthetic.Common;

public sealed class CorrelationMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var req = context.Request;
        var traceId = req.Headers[CorrelationHeaders.TraceId].FirstOrDefault() ?? Moculi.MoculiTrace.TraceId;
        var parentSpanId = req.Headers[CorrelationHeaders.ParentSpanId].FirstOrDefault()
                           ?? req.Headers[CorrelationHeaders.SpanId].FirstOrDefault();
        var requestId = req.Headers[CorrelationHeaders.RequestId].FirstOrDefault();
        var tenantId = req.Headers[CorrelationHeaders.TenantId].FirstOrDefault();
        var region = req.Headers[CorrelationHeaders.Region].FirstOrDefault();
        DateTimeOffset? eventTs = null;
        if (DateTimeOffset.TryParse(req.Headers[CorrelationHeaders.EventTs].FirstOrDefault(), out var parsedTs))
            eventTs = parsedTs;

        using var scope = CorrelationContext.Begin(traceId, parentSpanId, requestId, tenantId, region, eventTs);
        using var moculiScope = Moculi.MoculiTrace.Begin(CorrelationContext.Current?.TraceId);

        context.Response.OnStarting(() =>
        {
            var cur = CorrelationContext.Current;
            if (cur?.TraceId is not null) context.Response.Headers[CorrelationHeaders.TraceId] = cur.TraceId;
            if (cur?.RequestId is not null) context.Response.Headers[CorrelationHeaders.RequestId] = cur.RequestId;
            return Task.CompletedTask;
        });

        await next(context);
    }
}

public sealed class CorrelationPropagationHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var cur = CorrelationContext.Current;
        if (cur is not null)
        {
            if (cur.TraceId is not null && !request.Headers.Contains(CorrelationHeaders.TraceId))
                request.Headers.TryAddWithoutValidation(CorrelationHeaders.TraceId, cur.TraceId);
            if (cur.SpanId is not null && !request.Headers.Contains(CorrelationHeaders.ParentSpanId))
                request.Headers.TryAddWithoutValidation(CorrelationHeaders.ParentSpanId, cur.SpanId);
            if (cur.RequestId is not null && !request.Headers.Contains(CorrelationHeaders.RequestId))
                request.Headers.TryAddWithoutValidation(CorrelationHeaders.RequestId, cur.RequestId);
            if (cur.TenantId is not null && !request.Headers.Contains(CorrelationHeaders.TenantId))
                request.Headers.TryAddWithoutValidation(CorrelationHeaders.TenantId, cur.TenantId);
            if (cur.Region is not null && !request.Headers.Contains(CorrelationHeaders.Region))
                request.Headers.TryAddWithoutValidation(CorrelationHeaders.Region, cur.Region);
            if (cur.EventTs is not null && !request.Headers.Contains(CorrelationHeaders.EventTs))
                request.Headers.TryAddWithoutValidation(CorrelationHeaders.EventTs, cur.EventTs.Value.ToString("O"));
        }

        return base.SendAsync(request, cancellationToken);
    }
}

public static class CorrelationExtensions
{
    public static IServiceCollection AddSyntheticCorrelation(this IServiceCollection services)
    {
        services.AddTransient<CorrelationPropagationHandler>();
        services.ConfigureHttpClientDefaults(b => b.AddHttpMessageHandler<CorrelationPropagationHandler>());
        return services;
    }

    public static IApplicationBuilder UseSyntheticCorrelation(this IApplicationBuilder app) =>
        app.UseMiddleware<CorrelationMiddleware>();
}
