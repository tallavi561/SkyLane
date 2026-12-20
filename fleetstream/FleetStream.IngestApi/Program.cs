using System.Net.Http.Json;
using System.Text.Json;
using FleetStream.Contracts;
using Synthetic.Common;

var brokerUrl = Environment.GetEnvironmentVariable("BROKER_URL") ?? "http://localhost:4103";
var geofenceUrl = Environment.GetEnvironmentVariable("GEOFENCE_URL") ?? "http://localhost:4101";
var stateUrl = Environment.GetEnvironmentVariable("STATE_URL") ?? "http://localhost:4102";

var builder = ServiceBootstrap.CreateBuilder(
    args,
    system: "fleetstream",
    serviceName: "fleetstream-ingest-api",
    description: "Ingests GPS telemetry batches, hosts FleetStream Fault Controller and /ui dashboard",
    defaultPort: 4100,
    calls: ["fleetstream-broker", "fleetstream-geofence-worker", "fleetstream-state-worker"]);

builder.Services.AddHttpClient("broker", c => c.BaseAddress = new Uri(brokerUrl));
builder.Services.AddHttpClient("geofence", c => c.BaseAddress = new Uri(geofenceUrl));
builder.Services.AddHttpClient("state", c => c.BaseAddress = new Uri(stateUrl));

var groundTruth = new GroundTruthWriter("fleetstream");
builder.Services.AddSingleton(groundTruth);
builder.Services.AddSingleton(new FaultRegistry("fleetstream", groundTruth));
builder.Services.AddSingleton<IngestMetrics>();

var app = builder.Build();
app.ConfigureApp("fleetstream", "fleetstream-ingest-api");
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

app.MapPost("/telemetry", async (
    TelemetryEvent evt,
    IHttpClientFactory httpFactory,
    StructuredLogger log,
    IngestMetrics metrics,
    FaultRegistry faults) =>
{
    if (string.IsNullOrWhiteSpace(evt.DeviceId))
        return Results.BadRequest(new { error = "deviceId is required" });

    var enriched = EnrichEvent(evt, faults);
    CorrelationContext.SetTenantAndRegion(enriched.TenantId, enriched.Region);
    CorrelationContext.SetEventTs(enriched.EventTs);

    var pub = new PublishRequest(
        Topic: FleetStreamTopics.GpsEvents,
        Key: enriched.DeviceId,
        PayloadJson: JsonSerializer.Serialize(enriched, JsonOpts.Camel),
        TraceId: enriched.TraceId,
        ParentSpanId: CorrelationContext.Current?.SpanId,
        RequestId: enriched.RequestId,
        TenantId: enriched.TenantId,
        Region: enriched.Region);

    var broker = httpFactory.CreateClient("broker");
    var res = await broker.PostAsJsonAsync($"/topics/{FleetStreamTopics.GpsEvents}/publish", pub);
    metrics.RecordIngest(1);

    log.Info($"publish {FleetStreamTopics.GpsEvents} device={enriched.DeviceId} seq={enriched.SeqNum}",
        eventTs: enriched.EventTs, tenantId: enriched.TenantId, region: enriched.Region,
        extra: new() { ["deviceId"] = enriched.DeviceId, ["isPoison"] = enriched.IsPoison, ["faultTag"] = enriched.FaultTag });

    return Results.Accepted(value: new { status = "queued", deviceId = enriched.DeviceId, traceId = enriched.TraceId, brokerStatus = (int)res.StatusCode });
});

app.MapPost("/telemetry/batch", async (
    List<TelemetryEvent> events,
    IHttpClientFactory httpFactory,
    StructuredLogger log,
    IngestMetrics metrics,
    FaultRegistry faults) =>
{
    if (events.Count == 0) return Results.BadRequest(new { error = "empty batch" });

    var publishItems = new List<PublishRequest>(events.Count);
    foreach (var evt in events)
    {
        if (string.IsNullOrWhiteSpace(evt.DeviceId)) continue;
        var enriched = EnrichEvent(evt, faults);
        publishItems.Add(new PublishRequest(
            Topic: FleetStreamTopics.GpsEvents,
            Key: enriched.DeviceId,
            PayloadJson: JsonSerializer.Serialize(enriched, JsonOpts.Camel),
            TraceId: enriched.TraceId,
            ParentSpanId: CorrelationContext.Current?.SpanId,
            RequestId: enriched.RequestId,
            TenantId: enriched.TenantId,
            Region: enriched.Region));
    }

    var broker = httpFactory.CreateClient("broker");
    await broker.PostAsJsonAsync($"/topics/{FleetStreamTopics.GpsEvents}/publish-batch", publishItems);
    metrics.RecordIngest(publishItems.Count);

    var sample = events[0];
    log.Info($"publish {FleetStreamTopics.GpsEvents} batch count={publishItems.Count}",
        eventTs: sample.EventTs, tenantId: sample.TenantId, region: sample.Region);

    return Results.Accepted(value: new { accepted = publishItems.Count, traceId = CorrelationContext.Current?.TraceId });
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

    // If poison_pill is triggered, immediately inject a malformed telemetry message into the stream!
    if (string.Equals(active.FaultType, "poison_pill", StringComparison.OrdinalIgnoreCase))
    {
        var poison = new TelemetryEvent(
            DeviceId: active.DeviceId ?? "DRONE-POISON-999",
            TenantId: active.TenantId ?? "tenant-alpha",
            Region: active.Region ?? "il-central-1",
            Lat: 999.999,
            Lng: -999.999,
            SpeedKmh: -420,
            AltitudeM: -999,
            SeqNum: 999999,
            EventTs: DateTimeOffset.UtcNow,
            IngestTs: DateTimeOffset.UtcNow,
            TraceId: Moculi.MoculiTrace.NewTraceId(),
            IsPoison: true,
            FaultTag: active.IncidentId);
        var pub = new PublishRequest(
            FleetStreamTopics.GpsEvents, poison.DeviceId,
            JsonSerializer.Serialize(poison, JsonOpts.Camel),
            poison.TraceId, null, CorrelationContext.NewRequestId(), poison.TenantId, poison.Region);
        _ = Task.Run(async () =>
        {
            try { await httpFactory.CreateClient("broker").PostAsJsonAsync($"/topics/{FleetStreamTopics.GpsEvents}/publish", pub); }
            catch { /* best effort */ }
        });
    }

    await BroadcastFaultsAsync(faults, httpFactory);
    return Results.Ok(active);
});

app.MapDelete("/faults/{faultType}", async (string faultType, FaultRegistry faults, IHttpClientFactory httpFactory, StructuredLogger log) =>
{
    var removed = faults.Deactivate(faultType);
    if (removed)
        log.Info($"FAULT_DEACTIVATED type={faultType}");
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

// Internal endpoint polled by TelemetryGen
app.MapGet("/internal/faults", (FaultRegistry faults) => Results.Ok(faults.GetActive()));

// Unified state snapshot for /ui and SSE stream
app.MapGet("/ui/state", async (
    IHttpClientFactory httpFactory,
    FaultRegistry faults,
    IngestMetrics metrics,
    GroundTruthWriter gt) => Results.Ok(await BuildUiStateAsync(httpFactory, faults, metrics, gt)));

app.MapGet("/ui/events", async (
    HttpContext ctx,
    IHttpClientFactory httpFactory,
    FaultRegistry faults,
    IngestMetrics metrics,
    GroundTruthWriter gt) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers.Connection = "keep-alive";

    while (!ctx.RequestAborted.IsCancellationRequested)
    {
        var state = await BuildUiStateAsync(httpFactory, faults, metrics, gt);
        var json = JsonSerializer.Serialize(state, JsonOpts.Camel);
        await ctx.Response.WriteAsync($"data: {json}\n\n", ctx.RequestAborted);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
        await Task.Delay(1000, ctx.RequestAborted);
    }
});

// Proxied device state read (so monitoring/UI sees 200 OK stale reads cleanly)
app.MapGet("/devices/{deviceId}", async (string deviceId, IHttpClientFactory httpFactory) =>
{
    try
    {
        var res = await httpFactory.CreateClient("state").GetAsync($"/devices/{deviceId}");
        var body = await res.Content.ReadAsStringAsync();
        return Results.Content(body, "application/json", statusCode: (int)res.StatusCode);
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: 502);
    }
});

app.Run();

static TelemetryEvent EnrichEvent(TelemetryEvent evt, FaultRegistry faults)
{
    var now = DateTimeOffset.UtcNow;
    var eventTs = evt.EventTs == default ? now : evt.EventTs;
    string? faultTag = evt.FaultTag;

    if (faults.IsActive("clock_skew", evt.TenantId, evt.Region, evt.DeviceId))
    {
        var skewMinutes = Random.Shared.Next(2, 11);
        eventTs = now.AddMinutes(-skewMinutes);
        faultTag = $"clock_skew_-{skewMinutes}m";
    }

    return evt with
    {
        IngestTs = now,
        EventTs = eventTs,
        TraceId = evt.TraceId ?? CorrelationContext.Current?.TraceId ?? Moculi.MoculiTrace.NewTraceId(),
        SpanId = CorrelationContext.Current?.SpanId ?? Moculi.MoculiTrace.NewSpanId(),
        RequestId = evt.RequestId ?? CorrelationContext.Current?.RequestId ?? CorrelationContext.NewRequestId(),
        FaultTag = faultTag,
    };
}

static async Task BroadcastFaultsAsync(FaultRegistry faults, IHttpClientFactory httpFactory)
{
    var snapshot = faults.GetActive();
    var targets = new[] { "geofence", "state" };
    await Task.WhenAll(targets.Select(async t =>
    {
        try { await httpFactory.CreateClient(t).PostAsJsonAsync("/internal/faults", snapshot); }
        catch { /* downstream may not be up yet */ }
    }));
}

static async Task<object> BuildUiStateAsync(
    IHttpClientFactory httpFactory,
    FaultRegistry faults,
    IngestMetrics metrics,
    GroundTruthWriter gt)
{
    List<TopicStats> topics = [];
    List<GeoFenceAlert> alerts = [];
    List<DeviceState> devices = [];
    int staleCount = 0;
    int duplicateCount = 0;
    int lockTimeouts = 0;
    int poisonCount = 0;
    int workerRestarts = 0;
    double maxEventLagMs = 0;

    try
    {
        topics = await httpFactory.CreateClient("broker").GetFromJsonAsync<List<TopicStats>>("/topics/stats") ?? [];
    }
    catch { }

    try
    {
        var geo = await httpFactory.CreateClient("geofence").GetFromJsonAsync<GeoStatusDto>("/status");
        if (geo is not null)
        {
            alerts = geo.RecentAlerts ?? [];
            poisonCount = geo.PoisonCount;
            workerRestarts = geo.SimulatedRestarts;
            maxEventLagMs = geo.LastLagMs;
        }
    }
    catch { }

    try
    {
        var st = await httpFactory.CreateClient("state").GetFromJsonAsync<StateStatusDto>("/status");
        if (st is not null)
        {
            devices = st.Devices ?? [];
            staleCount = st.StaleReads;
            duplicateCount = st.DuplicateWrites;
            lockTimeouts = st.LockTimeouts;
        }
    }
    catch { }

    var gpsTopic = topics.FirstOrDefault(t => t.Topic == FleetStreamTopics.GpsEvents);
    var dlqTopic = topics.FirstOrDefault(t => t.Topic == FleetStreamTopics.GpsEventsDlq);
    var totalLag = gpsTopic?.GroupLags.Values.Sum() ?? 0;

    return new
    {
        ts = DateTimeOffset.UtcNow,
        rps = metrics.GetRps(),
        totalIngested = metrics.TotalIngested,
        totalLag,
        groupLags = gpsTopic?.GroupLags ?? new Dictionary<string, long>(),
        dlqSize = dlqTopic?.TotalMessages ?? 0,
        poisonCount,
        workerRestarts,
        maxEventLagMs,
        staleCount,
        duplicateCount,
        lockTimeouts,
        activeFaults = faults.GetActive(),
        recentGroundTruth = gt.GetRecent(10),
        alerts = alerts.Take(20).ToList(),
        devices,
    };
}

sealed class IngestMetrics
{
    private readonly Queue<DateTimeOffset> _timestamps = new();
    private readonly object _lock = new();
    private long _total;

    public long TotalIngested => Interlocked.Read(ref _total);

    public void RecordIngest(int count)
    {
        Interlocked.Add(ref _total, count);
        var now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            for (var i = 0; i < count; i++) _timestamps.Enqueue(now);
            Prune(now);
        }
    }

    public double GetRps()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            Prune(now);
            return Math.Round(_timestamps.Count / 5.0, 1);
        }
    }

    private void Prune(DateTimeOffset now)
    {
        var cutoff = now.AddSeconds(-5);
        while (_timestamps.Count > 0 && _timestamps.Peek() < cutoff)
            _timestamps.Dequeue();
    }
}

sealed record GeoStatusDto(List<GeoFenceAlert>? RecentAlerts, int PoisonCount, int SimulatedRestarts, double LastLagMs);
sealed record StateStatusDto(List<DeviceState>? Devices, int StaleReads, int DuplicateWrites, int LockTimeouts);

static class JsonOpts
{
    public static readonly JsonSerializerOptions Camel = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };
}
