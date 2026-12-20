using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using FleetStream.Contracts;
using Synthetic.Common;

var brokerUrl = Environment.GetEnvironmentVariable("BROKER_URL") ?? "http://localhost:4103";

var builder = ServiceBootstrap.CreateBuilder(
    args,
    system: "fleetstream",
    serviceName: "fleetstream-state-worker",
    description: "Maintains latest device state in Cache + DB history; simulates duplicate storms, cache drift and DB locks",
    defaultPort: 4102,
    calls: ["fleetstream-broker"]);

builder.Services.AddHttpClient("broker", c => c.BaseAddress = new Uri(brokerUrl));
builder.Services.AddSingleton(new FaultRegistry("fleetstream"));
builder.Services.AddSingleton<DeviceStateStore>();
builder.Services.AddHostedService<StateConsumer>();

var app = builder.Build();
app.ConfigureApp("fleetstream", "fleetstream-state-worker");

app.MapPost("/internal/faults", (List<ActiveFault> snapshot, FaultRegistry faults) =>
{
    faults.ReplaceFromSnapshot(snapshot);
    return Results.Ok(new { synced = snapshot.Count });
});

// Returns Cache state (which drifts from DB when cache_drift fault is active!)
app.MapGet("/devices/{deviceId}", (string deviceId, DeviceStateStore store, StructuredLogger log) =>
{
    var state = store.ReadFromCache(deviceId);
    if (state is null) return Results.NotFound(new { error = "device not found" });

    if (state.IsStale)
    {
        log.Warn($"CACHE_DRIFT_READ device={deviceId} returned stale state (200 OK)",
            eventTs: state.EventTs, tenantId: state.TenantId, region: state.Region,
            extra: new() { ["deviceId"] = deviceId, ["dbUpdatedTs"] = state.DbUpdatedTs, ["cacheUpdatedTs"] = state.CacheUpdatedTs });
    }

    return Results.Ok(state);
});

app.MapGet("/status", (DeviceStateStore store) => Results.Ok(store.GetStatus()));

app.Run();

sealed class DeviceStateStore
{
    private readonly ConcurrentDictionary<string, DeviceState> _db = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DeviceState> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _lastSeq = new(StringComparer.OrdinalIgnoreCase);

    private int _duplicateWrites;
    private int _staleReads;
    private int _lockTimeouts;

    public bool Upsert(TelemetryEvent evt, bool skipCacheInvalidation, out bool isDuplicate)
    {
        var now = DateTimeOffset.UtcNow;
        var prevSeq = _lastSeq.GetValueOrDefault(evt.DeviceId, -1);
        isDuplicate = evt.SeqNum <= prevSeq;
        if (isDuplicate) Interlocked.Increment(ref _duplicateWrites);
        else _lastSeq[evt.DeviceId] = evt.SeqNum;

        var inZone = evt.Lat >= 32.068 && evt.Lat <= 32.085 && evt.Lng >= 34.770 && evt.Lng <= 34.792;
        var dbState = new DeviceState(
            DeviceId: evt.DeviceId,
            TenantId: evt.TenantId,
            Region: evt.Region,
            Lat: evt.Lat,
            Lng: evt.Lng,
            SpeedKmh: evt.SpeedKmh,
            AltitudeM: evt.AltitudeM,
            SeqNum: evt.SeqNum,
            EventTs: evt.EventTs,
            DbUpdatedTs: now,
            CacheUpdatedTs: skipCacheInvalidation && _cache.TryGetValue(evt.DeviceId, out var existing) ? existing.CacheUpdatedTs : now,
            InGeoFence: inZone,
            IsStale: skipCacheInvalidation,
            IsFaulted: evt.IsPoison || evt.FaultTag is not null,
            StatusLabel: skipCacheInvalidation ? "stale" : inZone ? "geofence" : evt.FaultTag is not null ? "skew" : "ok");

        _db[evt.DeviceId] = dbState;
        if (!skipCacheInvalidation || !_cache.ContainsKey(evt.DeviceId))
        {
            _cache[evt.DeviceId] = dbState;
        }
        else if (_cache.TryGetValue(evt.DeviceId, out var oldCache))
        {
            _cache[evt.DeviceId] = oldCache with { IsStale = true, StatusLabel = "stale" };
            Interlocked.Increment(ref _staleReads);
        }

        return true;
    }

    public void RecordLockTimeout() => Interlocked.Increment(ref _lockTimeouts);

    public DeviceState? ReadFromCache(string deviceId)
    {
        if (_cache.TryGetValue(deviceId, out var cached))
        {
            if (cached.IsStale) Interlocked.Increment(ref _staleReads);
            return cached;
        }
        return _db.GetValueOrDefault(deviceId);
    }

    public object GetStatus() => new
    {
        devices = _cache.Values.OrderBy(d => d.DeviceId).Take(100).ToList(),
        staleReads = Volatile.Read(ref _staleReads),
        duplicateWrites = Volatile.Read(ref _duplicateWrites),
        lockTimeouts = Volatile.Read(ref _lockTimeouts),
    };
}

sealed class StateConsumer(
    IHttpClientFactory httpFactory,
    FaultRegistry faults,
    DeviceStateStore store,
    StructuredLogger log) : BackgroundService
{
    private const string ConsumerGroup = "state-worker";
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var broker = httpFactory.CreateClient("broker");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var msgs = await broker.GetFromJsonAsync<List<BrokerMessage>>(
                    $"/topics/{FleetStreamTopics.GpsEvents}/consume?group={ConsumerGroup}&max=25",
                    cancellationToken: stoppingToken) ?? [];

                if (msgs.Count == 0)
                {
                    await Task.Delay(250, stoppingToken);
                    continue;
                }

                bool skipCommit = false;
                long lastOffset = -1;

                foreach (var msg in msgs)
                {
                    using var corr = CorrelationContext.Begin(msg.TraceId, msg.ParentSpanId, msg.RequestId, msg.TenantId, msg.Region);
                    using var mocTrace = Moculi.MoculiTrace.Begin(msg.TraceId);

                    var evt = JsonSerializer.Deserialize<TelemetryEvent>(msg.PayloadJson, JsonOpts);
                    if (evt is null || evt.IsPoison)
                    {
                        lastOffset = msg.Offset;
                        continue;
                    }

                    // Fault: DB Write Concern / Lock (backpressure + tx timeout)
                    if (faults.IsActive("db_lock", evt.TenantId, evt.Region, evt.DeviceId))
                    {
                        await Task.Delay(350, stoppingToken);
                        if (Random.Shared.NextDouble() < 0.4)
                        {
                            store.RecordLockTimeout();
                            log.Error($"DB_TX_TIMEOUT device={evt.DeviceId} lock wait exceeded 300ms (backpressure building)",
                                eventTs: evt.EventTs, tenantId: evt.TenantId, region: evt.Region,
                                extra: new() { ["deviceId"] = evt.DeviceId, ["fault"] = "db_lock" });
                            continue;
                        }
                    }

                    var cacheDrift = faults.IsActive("cache_drift", evt.TenantId, evt.Region, evt.DeviceId);
                    store.Upsert(evt, cacheDrift, out var isDuplicate);

                    if (isDuplicate)
                    {
                        log.Warn($"DUPLICATE_EVENT_PROCESSED device={evt.DeviceId} seq={evt.SeqNum} offset={msg.Offset}",
                            eventTs: evt.EventTs, tenantId: evt.TenantId, region: evt.Region,
                            extra: new() { ["deviceId"] = evt.DeviceId, ["seqNum"] = evt.SeqNum });
                    }

                    if (faults.IsActive("duplicate_storm", evt.TenantId, evt.Region, evt.DeviceId))
                        skipCommit = true;

                    lastOffset = msg.Offset;
                }

                if (lastOffset >= 0 && !skipCommit)
                {
                    await broker.PostAsJsonAsync($"/topics/{FleetStreamTopics.GpsEvents}/commit",
                        new CommitRequest(ConsumerGroup, lastOffset), stoppingToken);
                }
                else if (skipCommit)
                {
                    log.Warn($"OFFSET_COMMIT_SKIPPED group={ConsumerGroup} offset={lastOffset} (duplicate_storm fault active)");
                    await Task.Delay(400, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.Error($"state consume {FleetStreamTopics.GpsEvents} failed", ex);
                await Task.Delay(1000, stoppingToken);
            }
        }
    }
}
