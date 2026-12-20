using IntelliPipe.Contracts;
using Synthetic.Common;

var builder = ServiceBootstrap.CreateBuilder(
    args,
    system: "intellipipe",
    serviceName: "intellipipe-ai-mock",
    description: "External AI provider mock with variable latency, 429 quota, 503 retry storms, tail p99, schema drift and silent confidence drops",
    defaultPort: 4203);

builder.Services.AddSingleton(new FaultRegistry("intellipipe"));

var app = builder.Build();
app.ConfigureApp("intellipipe", "intellipipe-ai-mock");

app.MapPost("/internal/faults", (List<ActiveFault> snapshot, FaultRegistry faults) =>
{
    faults.ReplaceFromSnapshot(snapshot);
    return Results.Ok(new { synced = snapshot.Count });
});

app.MapPost("/infer", async (PipelineRequest req, FaultRegistry faults, StructuredLogger log) =>
{
    var isLarge = string.Equals(req.Size, "large", StringComparison.OrdinalIgnoreCase);

    // Fault: Rate limit (429) per tenant
    if (faults.IsActive("rate_limit_429", req.TenantId, req.Region))
    {
        log.Warn($"AI_MOCK_429_QUOTA tenant={req.TenantId}", tenantId: req.TenantId, region: req.Region,
            extra: new() { ["statusCode"] = 429, ["fault"] = "rate_limit_429" });
        return Results.Json(new { error = "tenant quota exceeded", retryAfterSec = 5 }, statusCode: 429);
    }

    // Fault: Retry storm (transient 503s)
    if (faults.IsActive("retry_storm", req.TenantId, req.Region) && Random.Shared.NextDouble() < 0.75)
    {
        log.Error($"AI_MOCK_503_TRANSIENT tenant={req.TenantId}", tenantId: req.TenantId, region: req.Region,
            extra: new() { ["statusCode"] = 503, ["fault"] = "retry_storm" });
        return Results.Json(new { error = "ai provider temporarily unavailable" }, statusCode: 503);
    }

    // Base latency scaled by input size
    var delayMs = isLarge ? Random.Shared.Next(180, 380) : Random.Shared.Next(45, 130);

    // Fault: Timeout cascade (exceeds API Gateway timeout of 2500ms)
    if (faults.IsActive("timeout_cascade", req.TenantId, req.Region))
    {
        delayMs = 3400;
        log.Warn($"AI_MOCK_TIMEOUT_CASCADE delayMs={delayMs} tenant={req.TenantId}", tenantId: req.TenantId, region: req.Region);
    }
    // Fault: Tail latency spike (p99 only on ~20% of large requests)
    else if (isLarge && faults.IsActive("tail_latency_p99", req.TenantId, req.Region) && Random.Shared.NextDouble() < 0.25)
    {
        delayMs = Random.Shared.Next(1500, 2200);
        log.Warn($"AI_MOCK_TAIL_SPIKE delayMs={delayMs} tenant={req.TenantId}", tenantId: req.TenantId, region: req.Region);
    }

    await Task.Delay(delayMs);

    // Fault: Silent Quality Regression (200 OK, valid schema, low confidence)
    var qualityDrop = faults.IsActive("quality_regression", req.TenantId, req.Region);
    var confidence = qualityDrop
        ? Math.Round(0.18 + Random.Shared.NextDouble() * 0.22, 3)
        : Math.Round(0.84 + Random.Shared.NextDouble() * 0.14, 3);

    // Fault: Schema Drift (200 OK, renamed key breaks Orchestrator parser contract!)
    if (faults.IsActive("schema_drift", req.TenantId, req.Region))
    {
        log.Warn($"AI_MOCK_SCHEMA_DRIFT returning pred_v2 instead of prediction tenant={req.TenantId}",
            tenantId: req.TenantId, region: req.Region);
        return Results.Ok(new
        {
            model = "intellipipe-v2.1-drift",
            pred_v2 = new { label = "approved", score = confidence },
            latencyMs = delayMs,
        });
    }

    log.Info($"AI_MOCK_OK size={req.Size} delayMs={delayMs} confidence={confidence}",
        tenantId: req.TenantId, region: req.Region,
        extra: new() { ["confidence"] = confidence, ["delayMs"] = delayMs });

    return Results.Ok(new
    {
        model = "intellipipe-v2.0",
        prediction = new { label = "approved", confidence },
        latencyMs = delayMs,
    });
});

app.Run();
