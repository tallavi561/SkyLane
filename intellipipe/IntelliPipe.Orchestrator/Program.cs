using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using IntelliPipe.Contracts;
using Synthetic.Common;

var gatewayUrl = Environment.GetEnvironmentVariable("GATEWAY_URL") ?? "http://localhost:4200";
var algoUrl = Environment.GetEnvironmentVariable("ALGO_URL") ?? "http://localhost:4202";
var aiMockUrl = Environment.GetEnvironmentVariable("AI_MOCK_URL") ?? "http://localhost:4203";

var builder = ServiceBootstrap.CreateBuilder(
    args,
    system: "intellipipe",
    serviceName: "intellipipe-orchestrator",
    description: "Synchronous pipeline orchestrator with retries, backoff/jitter, circuit breaker, Fault Controller and /ui",
    defaultPort: 4201,
    calls: ["intellipipe-algo-engine", "intellipipe-ai-mock"]);

builder.Services.AddHttpClient("gateway", c => c.BaseAddress = new Uri(gatewayUrl));
builder.Services.AddHttpClient("algo", c => { c.BaseAddress = new Uri(algoUrl); c.Timeout = TimeSpan.FromSeconds(10); });
builder.Services.AddHttpClient("ai", c => { c.BaseAddress = new Uri(aiMockUrl); c.Timeout = TimeSpan.FromSeconds(10); });

var groundTruth = new GroundTruthWriter("intellipipe");
builder.Services.AddSingleton(groundTruth);
builder.Services.AddSingleton(new FaultRegistry("intellipipe", groundTruth));
builder.Services.AddSingleton<OrchestratorState>();

var app = builder.Build();
app.ConfigureApp("intellipipe", "intellipipe-orchestrator");
app.UseStaticFiles();

app.MapGet("/", () => Results.Redirect("/ui"));
app.MapGet("/ui", async (HttpContext ctx) =>
{
    var path = Path.Combine(app.Environment.ContentRootPath, "wwwroot", "ui", "index.html");
    if (!File.Exists(path)) return Results.NotFound("UI file missing");
    ctx.Response.ContentType = "text/html; charset=utf-8";
    await ctx.Response.SendFileAsync(path);
    return Results.Empty;
});

app.MapPost("/execute", async (
    PipelineRequest req,
    IHttpClientFactory httpFactory,
    OrchestratorState state,
    FaultRegistry faults,
    StructuredLogger log) =>
{
    var sw = Stopwatch.StartNew();
    var tenantId = string.IsNullOrWhiteSpace(req.TenantId) ? "tenant-alpha" : req.TenantId.Trim();
    var region = string.IsNullOrWhiteSpace(req.Region) ? "il-central-1" : req.Region.Trim();
    var size = string.Equals(req.Size, "large", StringComparison.OrdinalIgnoreCase) ? "large" : "small";
    CorrelationContext.SetTenantAndRegion(tenantId, region);

    var traceId = CorrelationContext.Current?.TraceId ?? Moculi.MoculiTrace.NewTraceId();
    var requestId = CorrelationContext.Current?.RequestId ?? CorrelationContext.NewRequestId();

    double algoMemMb = 0;
    try
    {
        var algoClient = httpFactory.CreateClient("algo");
        var algoRes = await algoClient.PostAsJsonAsync("/compute", req with { TenantId = tenantId, Region = region, Size = size });
        var algo = await algoRes.Content.ReadFromJsonAsync<AlgoResult>();
        algoMemMb = algo?.MemoryMb ?? 0;
    }
    catch (Exception ex)
    {
        sw.Stop();
        log.Error($"ORCH_ALGO_FAILED tenant={tenantId}", ex);
        state.Record(new PipelineExecutionRecord(DateTimeOffset.UtcNow, traceId, requestId, tenantId, size, 502, sw.Elapsed.TotalMilliseconds, 1, null, false, false, algoMemMb, ex.Message));
        return Results.Json(new { error = "algo engine error", detail = ex.Message }, statusCode: 502);
    }

    // Circuit Breaker check (can be disabled to reproduce Timeout Cascade!)
    if (state.CircuitBreakerEnabled && state.IsCircuitOpen())
    {
        sw.Stop();
        log.Warn($"ORCH_CIRCUIT_OPEN fast-fail 503 tenant={tenantId}");
        state.Record(new PipelineExecutionRecord(DateTimeOffset.UtcNow, traceId, requestId, tenantId, size, 503, sw.Elapsed.TotalMilliseconds, 0, null, false, false, algoMemMb, "circuit_open"));
        return Results.Json(new { error = "circuit breaker open" }, statusCode: 503);
    }

    // Retry loop with optional jitter
    var aiClient = httpFactory.CreateClient("ai");
    var maxRetries = faults.IsActive("retry_storm", tenantId, region) ? 3 : state.MaxRetries;
    var jitter = !faults.IsActive("retry_storm", tenantId, region) && state.RetryJitterEnabled;

    HttpResponseMessage? aiResponse = null;
    var attempts = 0;
    string? lastError = null;
    int lastStatus = 500;

    for (var attempt = 1; attempt <= maxRetries + 1; attempt++)
    {
        attempts = attempt;
        try
        {
            aiResponse = await aiClient.PostAsJsonAsync("/infer", req with { TenantId = tenantId, Region = region, Size = size });
            lastStatus = (int)aiResponse.StatusCode;
            if (aiResponse.IsSuccessStatusCode || lastStatus == 429)
                break;

            lastError = $"ai returned {lastStatus}";
            if (attempt <= maxRetries)
            {
                var delay = jitter ? 40 * attempt + Random.Shared.Next(20, 120) : 25;
                log.Warn($"ORCH_RETRY attempt={attempt} status={lastStatus} jitter={jitter} delayMs={delay}", tenantId: tenantId, region: region);
                await Task.Delay(delay);
            }
        }
        catch (Exception ex)
        {
            lastError = ex.Message;
            lastStatus = 504;
            if (attempt <= maxRetries)
                await Task.Delay(jitter ? 50 + Random.Shared.Next(10, 90) : 20);
        }
    }

    sw.Stop();

    if (aiResponse is null || !aiResponse.IsSuccessStatusCode)
    {
        if (lastStatus >= 500) state.RecordFailure();
        var finalCode = lastStatus == 429 ? 429 : lastStatus == 503 ? 503 : 504;
        log.LogErrorOrWarn(finalCode, $"ORCH_AI_FAILED status={finalCode} attempts={attempts} tenant={tenantId} err={lastError}", tenantId, region);
        state.Record(new PipelineExecutionRecord(DateTimeOffset.UtcNow, traceId, requestId, tenantId, size, finalCode, sw.Elapsed.TotalMilliseconds, attempts, null, false, false, algoMemMb, lastError));
        return Results.Json(new { error = lastError ?? "ai call failed", attempts, statusCode = finalCode }, statusCode: finalCode);
    }

    state.RecordSuccess();
    var rawJson = await aiResponse.Content.ReadAsStringAsync();
    double? confidence = null;
    bool schemaDrift = false;
    bool qualityDegraded = false;

    try
    {
        using var doc = JsonDocument.Parse(rawJson);
        if (doc.RootElement.TryGetProperty("prediction", out var pred) && pred.TryGetProperty("confidence", out var confProp))
        {
            confidence = confProp.GetDouble();
            if (confidence < 0.6)
            {
                qualityDegraded = true;
                log.Warn($"SILENT_QUALITY_REGRESSION confidence={confidence} threshold=0.6 tenant={tenantId} (200 OK)",
                    tenantId: tenantId, region: region,
                    extra: new() { ["confidence"] = confidence, ["statusCode"] = 200 });
            }
        }
        else
        {
            schemaDrift = true;
            log.Error($"SCHEMA_DRIFT_PARSE_ERROR missing 'prediction.confidence' in 200 OK response from AI Mock tenant={tenantId}",
                tenantId: tenantId, region: region,
                extra: new() { ["statusCode"] = 200, ["fault"] = "schema_drift" });
        }
    }
    catch (JsonException jex)
    {
        schemaDrift = true;
        log.Error($"SCHEMA_DRIFT_JSON_ERROR tenant={tenantId}", jex);
    }

    state.Record(new PipelineExecutionRecord(
        DateTimeOffset.UtcNow, traceId, requestId, tenantId, size,
        200, Math.Round(sw.Elapsed.TotalMilliseconds, 1), attempts,
        confidence, schemaDrift, qualityDegraded, algoMemMb,
        schemaDrift ? "ParseError: missing prediction.confidence" : null));

    return Results.Ok(new
    {
        traceId,
        requestId,
        tenantId,
        size,
        attempts,
        latencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
        confidence,
        schemaDrift,
        qualityDegraded,
    });
});

// Manual request launcher via API Gateway (tests real timeout cascades!)
app.MapPost("/launch", async (LaunchRequest req, IHttpClientFactory httpFactory) =>
{
    var gw = httpFactory.CreateClient("gateway");
    var count = req.Burst ? 10 : 1;
    var tasks = Enumerable.Range(0, count).Select(async _ =>
    {
        var p = new PipelineRequest(req.TenantId ?? "tenant-alpha", req.Size ?? "small", Guid.NewGuid().ToString("N")[..12]);
        try
        {
            using var res = await gw.PostAsJsonAsync("/process", p);
            return (int)res.StatusCode;
        }
        catch { return 504; }
    });
    var statuses = await Task.WhenAll(tasks);
    return Results.Ok(new { sent = count, statuses });
});

app.MapPost("/options", (OrchestratorOptionsDto opts, OrchestratorState state) =>
{
    state.UpdateOptions(opts);
    return Results.Ok(state.GetOptions());
});

// Fault Controller endpoints
app.MapGet("/faults", (FaultRegistry faults) => Results.Ok(faults.GetActive()));

app.MapGet("/ground-truth", (GroundTruthWriter gt, int? take) =>
    Results.Ok(new { filePath = gt.FilePath, recent = gt.GetRecent(Math.Clamp(take ?? 50, 1, 200)) }));

app.MapPost("/faults", async (FaultActivationRequest req, FaultRegistry faults, IHttpClientFactory httpFactory, StructuredLogger log) =>
{
    var active = faults.Activate(req);
    log.Warn($"FAULT_ACTIVATED type={active.FaultType} incidentId={active.IncidentId} target={active.TargetService} ttl={req.TtlSeconds ?? 60}s",
        tenantId: active.TenantId ?? "all", region: active.Region ?? "all",
        extra: new() { ["incidentId"] = active.IncidentId, ["faultType"] = active.FaultType });
    await BroadcastFaultsAsync(faults, httpFactory);
    return Results.Ok(active);
});

app.MapDelete("/faults/{faultType}", async (string faultType, FaultRegistry faults, IHttpClientFactory httpFactory, StructuredLogger log) =>
{
    var removed = faults.Deactivate(faultType);
    if (removed) log.Info($"FAULT_DEACTIVATED type={faultType}");
    await BroadcastFaultsAsync(faults, httpFactory);
    return Results.Ok(new { faultType, deactivated = removed });
});

app.MapPost("/faults/clear", async (FaultRegistry faults, IHttpClientFactory httpFactory, StructuredLogger log) =>
{
    var count = faults.ClearAll();
    log.Info($"FAULTS_CLEARED count={count}");
    await BroadcastFaultsAsync(faults, httpFactory);
    return Results.Ok(new { cleared = count });
});

app.MapGet("/ui/state", async (OrchestratorState state, FaultRegistry faults, IHttpClientFactory httpFactory, GroundTruthWriter gt) =>
    Results.Ok(await BuildUiStateAsync(state, faults, httpFactory, gt)));

app.MapGet("/ui/events", async (HttpContext ctx, OrchestratorState state, FaultRegistry faults, IHttpClientFactory httpFactory, GroundTruthWriter gt) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers.Connection = "keep-alive";
    var jsonOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    while (!ctx.RequestAborted.IsCancellationRequested)
    {
        var payload = await BuildUiStateAsync(state, faults, httpFactory, gt);
        await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(payload, jsonOpts)}\n\n", ctx.RequestAborted);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
        await Task.Delay(1000, ctx.RequestAborted);
    }
});

app.Run();

static async Task BroadcastFaultsAsync(FaultRegistry faults, IHttpClientFactory httpFactory)
{
    var snapshot = faults.GetActive();
    await Task.WhenAll(new[] { "algo", "ai" }.Select(async t =>
    {
        try { await httpFactory.CreateClient(t).PostAsJsonAsync("/internal/faults", snapshot); }
        catch { }
    }));
}

static async Task<object> BuildUiStateAsync(
    OrchestratorState state,
    FaultRegistry faults,
    IHttpClientFactory httpFactory,
    GroundTruthWriter gt)
{
    double algoRssMb = 0, algoLeakedMb = 0;
    try
    {
        var m = await httpFactory.CreateClient("algo").GetFromJsonAsync<AlgoMetricsDto>("/metrics");
        if (m is not null) { algoRssMb = m.RssMb; algoLeakedMb = m.LeakedMb; }
    }
    catch { }

    return state.BuildSnapshot(faults.GetActive(), gt.GetRecent(10), algoRssMb, algoLeakedMb);
}

sealed record LaunchRequest(string? TenantId, string? Size, bool Burst);
sealed record AlgoMetricsDto(double RssMb, double LeakedMb, double GcHeapMb);

static class LogExt
{
    public static void LogErrorOrWarn(this StructuredLogger log, int statusCode, string msg, string tenantId, string region)
    {
        if (statusCode >= 500) log.Error(msg, tenantId: tenantId, region: region);
        else log.Warn(msg, tenantId: tenantId, region: region);
    }
}

sealed class OrchestratorState
{
    private readonly List<PipelineExecutionRecord> _recent = new();
    private readonly LatencyTracker _latency = new(400);
    private readonly object _lock = new();

    private long _totalRequests;
    private long _totalAttempts;
    private int _consecutiveFailures;
    private DateTimeOffset _circuitOpenUntil = DateTimeOffset.MinValue;
    private int _count429;
    private int _count504;
    private int _driftCount;
    private int _degradedCount;

    public bool CircuitBreakerEnabled { get; private set; }
    public bool RetryJitterEnabled { get; private set; } = true;
    public int MaxRetries { get; private set; } = 2;

    public void UpdateOptions(OrchestratorOptionsDto dto)
    {
        CircuitBreakerEnabled = dto.CircuitBreakerEnabled;
        RetryJitterEnabled = dto.RetryJitterEnabled;
        MaxRetries = Math.Clamp(dto.MaxRetries, 0, 5);
    }

    public object GetOptions() => new { CircuitBreakerEnabled, RetryJitterEnabled, MaxRetries };

    public bool IsCircuitOpen() => DateTimeOffset.UtcNow < _circuitOpenUntil;

    public void RecordFailure()
    {
        var fails = Interlocked.Increment(ref _consecutiveFailures);
        if (CircuitBreakerEnabled && fails >= 5)
            _circuitOpenUntil = DateTimeOffset.UtcNow.AddSeconds(10);
    }

    public void RecordSuccess() => Interlocked.Exchange(ref _consecutiveFailures, 0);

    public void Record(PipelineExecutionRecord rec)
    {
        _latency.Record(rec.LatencyMs);
        Interlocked.Increment(ref _totalRequests);
        Interlocked.Add(ref _totalAttempts, rec.Attempts);
        if (rec.StatusCode == 429) Interlocked.Increment(ref _count429);
        if (rec.StatusCode == 504) Interlocked.Increment(ref _count504);
        if (rec.SchemaDrift) Interlocked.Increment(ref _driftCount);
        if (rec.QualityDegraded) Interlocked.Increment(ref _degradedCount);

        lock (_lock)
        {
            _recent.Insert(0, rec);
            if (_recent.Count > 60) _recent.RemoveAt(_recent.Count - 1);
        }
    }

    public object BuildSnapshot(
        IReadOnlyList<ActiveFault> activeFaults,
        IReadOnlyList<GroundTruthRecord> recentGt,
        double algoRssMb,
        double algoLeakedMb)
    {
        var total = Interlocked.Read(ref _totalRequests);
        var attempts = Interlocked.Read(ref _totalAttempts);
        var amp = total == 0 ? 1.0 : Math.Round((double)attempts / total, 2);

        List<PipelineExecutionRecord> rows;
        lock (_lock) rows = _recent.Take(25).ToList();

        return new
        {
            ts = DateTimeOffset.UtcNow,
            latency = _latency.GetSnapshot(),
            totalRequests = total,
            amplificationFactor = amp,
            count429 = Volatile.Read(ref _count429),
            count504 = Volatile.Read(ref _count504),
            driftCount = Volatile.Read(ref _driftCount),
            degradedCount = Volatile.Read(ref _degradedCount),
            algoRssMb,
            algoLeakedMb,
            circuitOpen = IsCircuitOpen(),
            options = GetOptions(),
            activeFaults,
            recentGroundTruth = recentGt,
            requests = rows,
        };
    }
}
