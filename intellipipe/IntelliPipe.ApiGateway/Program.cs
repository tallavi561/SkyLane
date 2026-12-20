using System.Net.Http.Json;
using IntelliPipe.Contracts;
using Synthetic.Common;

var orchestratorUrl = Environment.GetEnvironmentVariable("ORCHESTRATOR_URL") ?? "http://localhost:4201";
var gatewayTimeoutMs = int.TryParse(Environment.GetEnvironmentVariable("GATEWAY_TIMEOUT_MS"), out var gt) ? Math.Clamp(gt, 500, 30_000) : 2500;

var builder = ServiceBootstrap.CreateBuilder(
    args,
    system: "intellipipe",
    serviceName: "intellipipe-api-gateway",
    description: "Enforces hard gateway timeout, tenant headers and routes synchronous requests to Orchestrator",
    defaultPort: 4200,
    calls: ["intellipipe-orchestrator"]);

builder.Services.AddHttpClient("orchestrator", c =>
{
    c.BaseAddress = new Uri(orchestratorUrl);
    c.Timeout = TimeSpan.FromMilliseconds(gatewayTimeoutMs);
});

var app = builder.Build();
app.ConfigureApp("intellipipe", "intellipipe-api-gateway");

app.MapPost("/process", async (PipelineRequest req, IHttpClientFactory httpFactory, StructuredLogger log) =>
{
    var tenantId = string.IsNullOrWhiteSpace(req.TenantId) ? "tenant-alpha" : req.TenantId.Trim();
    var region = string.IsNullOrWhiteSpace(req.Region) ? "il-central-1" : req.Region.Trim();
    CorrelationContext.SetTenantAndRegion(tenantId, region);

    var sw = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        var client = httpFactory.CreateClient("orchestrator");
        using var res = await client.PostAsJsonAsync("/execute", req with { TenantId = tenantId, Region = region });
        var body = await res.Content.ReadAsStringAsync();
        sw.Stop();

        if ((int)res.StatusCode >= 500)
            log.Error($"GATEWAY_UPSTREAM_ERROR status={(int)res.StatusCode} tenant={tenantId} size={req.Size} durationMs={sw.ElapsedMilliseconds}");
        else if ((int)res.StatusCode == 429)
            log.Warn($"GATEWAY_RATE_LIMITED tenant={tenantId} size={req.Size} durationMs={sw.ElapsedMilliseconds}");
        else
            log.Info($"GATEWAY_OK status={(int)res.StatusCode} tenant={tenantId} size={req.Size} durationMs={sw.ElapsedMilliseconds}");

        return Results.Content(body, "application/json", statusCode: (int)res.StatusCode);
    }
    catch (TaskCanceledException)
    {
        sw.Stop();
        log.Error($"GATEWAY_TIMEOUT_504 tenant={tenantId} size={req.Size} timeoutMs={gatewayTimeoutMs} durationMs={sw.ElapsedMilliseconds}",
            extra: new() { ["statusCode"] = 504, ["size"] = req.Size, ["timeoutMs"] = gatewayTimeoutMs });
        return Results.Json(new { error = "gateway timeout", statusCode = 504, timeoutMs = gatewayTimeoutMs }, statusCode: 504);
    }
    catch (HttpRequestException ex)
    {
        sw.Stop();
        log.Error($"GATEWAY_BAD_GATEWAY_502 tenant={tenantId}", ex);
        return Results.Json(new { error = "orchestrator unreachable", detail = ex.Message }, statusCode: 502);
    }
});

app.Run();
