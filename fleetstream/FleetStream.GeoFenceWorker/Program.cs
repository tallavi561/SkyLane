using System.Net.Http.Json;
using System.Text.Json;
using FleetStream.Contracts;
using Synthetic.Common;

var brokerUrl = Environment.GetEnvironmentVariable("BROKER_URL") ?? "http://localhost:4103";

var builder = ServiceBootstrap.CreateBuilder(
    args,
    system: "fleetstream",
    serviceName: "fleetstream-geofence-worker",
    description: "Consumes gps-events from broker, checks geo-fence polygons, emits alerts and DLQ entries",
    defaultPort: 4101,
    calls: ["fleetstream-broker"]);

builder.Services.AddHttpClient("broker", c => c.BaseAddress = new Uri(brokerUrl));
builder.Services.AddSingleton(new FaultRegistry("fleetstream"));
builder.Services.AddSingleton<GeoFenceState>();
builder.Services.AddHostedService<GeoFenceConsumer>();

var app = builder.Build();
app.ConfigureApp("fleetstream", "fleetstream-geofence-worker");

app.MapPost("/internal/faults", (List<ActiveFault> snapshot, FaultRegistry faults) =>
{
    faults.ReplaceFromSnapshot(snapshot);
    return Results.Ok(new { synced = snapshot.Count });
});

app.MapGet("/status", (GeoFenceState state) => Results.Ok(state.GetStatus()));

app.Run();

sealed class GeoFenceState
{
    private readonly List<GeoFenceAlert> _alerts = new();
    private readonly object _lock = new();
    private int _poisonCount;
    private int _restarts;
    private double _lastLagMs;
    private long _processed;

    public void AddAlert(GeoFenceAlert alert)
    {
        lock (_lock)
        {
            _alerts.Insert(0, alert);
            if (_alerts.Count > 100) _alerts.RemoveAt(_alerts.Count - 1);
        }
    }

    public void RecordProcessed(double lagMs)
    {
        Interlocked.Increment(ref _processed);
        Volatile.Write(ref _lastLagMs, Math.Round(lagMs, 1));
    }

    public void RecordPoison()
    {
        Interlocked.Increment(ref _poisonCount);
        Interlocked.Increment(ref _restarts);
    }

    public object GetStatus()
    {
        lock (_lock)
        {
            return new
            {
                processed = Interlocked.Read(ref _processed),
                poisonCount = Volatile.Read(ref _poisonCount),
                simulatedRestarts = Volatile.Read(ref _restarts),
                lastLagMs = Volatile.Read(ref _lastLagMs),
                recentAlerts = _alerts.Take(30).ToList(),
            };
        }
    }
}

sealed class GeoFenceConsumer(
    IHttpClientFactory httpFactory,
    FaultRegistry faults,
    GeoFenceState state,
    StructuredLogger log) : BackgroundService
{
    private const string ConsumerGroup = "geofence-worker";
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    // Restricted rectangular zone in central Tel Aviv area
    private const double ZoneMinLat = 32.068, ZoneMaxLat = 32.085, ZoneMinLng = 34.770, ZoneMaxLng = 34.792;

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

                long lastOffset = -1;
                foreach (var msg in msgs)
                {
                    using var corr = CorrelationContext.Begin(msg.TraceId, msg.ParentSpanId, msg.RequestId, msg.TenantId, msg.Region);
                    using var mocTrace = Moculi.MoculiTrace.Begin(msg.TraceId);

                    var evt = JsonSerializer.Deserialize<TelemetryEvent>(msg.PayloadJson, JsonOpts);
                    if (evt is null)
                    {
                        lastOffset = msg.Offset;
                        continue;
                    }

                    CorrelationContext.SetEventTs(evt.EventTs);

                    // Fault: Consumer Lag Spike (slow down worker)
                    if (faults.IsActive("lag_spike", evt.TenantId, evt.Region, evt.DeviceId))
                    {
                        await Task.Delay(450, stoppingToken);
                    }

                    // Fault: Poison Pill Loop
                    if (evt.IsPoison || Math.Abs(evt.Lat) > 90 || Math.Abs(evt.Lng) > 180 || evt.SpeedKmh < 0)
                    {
                        state.RecordPoison();
                        log.Error($"POISON_PILL detected on {FleetStreamTopics.GpsEvents} offset={msg.Offset} device={evt.DeviceId} coords=({evt.Lat},{evt.Lng}) -> routing to DLQ",
                            eventTs: evt.EventTs, tenantId: evt.TenantId, region: evt.Region,
                            extra: new() { ["offset"] = msg.Offset, ["deviceId"] = evt.DeviceId, ["faultTag"] = evt.FaultTag });

                        await broker.PostAsJsonAsync($"/topics/{FleetStreamTopics.GpsEventsDlq}/publish", new PublishRequest(
                            FleetStreamTopics.GpsEventsDlq, evt.DeviceId, msg.PayloadJson,
                            msg.TraceId, CorrelationContext.Current?.SpanId, msg.RequestId, evt.TenantId, evt.Region), stoppingToken);

                        lastOffset = msg.Offset;
                        continue;
                    }

                    var lagMs = (DateTimeOffset.UtcNow - evt.EventTs).TotalMilliseconds;
                    state.RecordProcessed(lagMs);

                    // Detect clock skew / out-of-order anomaly
                    if (lagMs > 90_000)
                    {
                        log.Warn($"CLOCK_SKEW_DETECTED device={evt.DeviceId} eventLagMs={Math.Round(lagMs)}ms",
                            eventTs: evt.EventTs, tenantId: evt.TenantId, region: evt.Region,
                            extra: new() { ["deviceId"] = evt.DeviceId, ["eventLagMs"] = Math.Round(lagMs) });
                    }

                    // Geo-fence check
                    var inside = evt.Lat >= ZoneMinLat && evt.Lat <= ZoneMaxLat && evt.Lng >= ZoneMinLng && evt.Lng <= ZoneMaxLng;
                    if (inside)
                    {
                        var alert = new GeoFenceAlert(
                            AlertId: $"gf_{Guid.NewGuid().ToString("N")[..8]}",
                            DeviceId: evt.DeviceId,
                            TenantId: evt.TenantId,
                            Region: evt.Region,
                            ZoneName: "TLV-Restricted-Zone-A",
                            Lat: evt.Lat,
                            Lng: evt.Lng,
                            EventTs: evt.EventTs,
                            DetectedTs: DateTimeOffset.UtcNow,
                            Reason: lagMs > 90_000 ? "stale_event_possible_false_geofence" : "polygon_crossed",
                            TraceId: msg.TraceId);

                        state.AddAlert(alert);
                        log.Warn($"GEOFENCE_ALERT device={evt.DeviceId} zone={alert.ZoneName} reason={alert.Reason}",
                            eventTs: evt.EventTs, tenantId: evt.TenantId, region: evt.Region,
                            extra: new() { ["alertId"] = alert.AlertId, ["deviceId"] = evt.DeviceId, ["eventLagMs"] = Math.Round(lagMs) });
                    }

                    lastOffset = msg.Offset;
                }

                if (lastOffset >= 0)
                {
                    await broker.PostAsJsonAsync($"/topics/{FleetStreamTopics.GpsEvents}/commit",
                        new CommitRequest(ConsumerGroup, lastOffset), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.Error($"consume {FleetStreamTopics.GpsEvents} failed", ex);
                await Task.Delay(1000, stoppingToken);
            }
        }
    }
}
