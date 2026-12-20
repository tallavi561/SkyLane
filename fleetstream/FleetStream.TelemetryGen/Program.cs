using System.Net.Http.Json;
using FleetStream.Contracts;
using Moculi;
using Synthetic.Common;

var ingestUrl = Environment.GetEnvironmentVariable("INGEST_URL") ?? "http://localhost:4100";
var deviceCount = int.TryParse(Environment.GetEnvironmentVariable("DEVICE_COUNT"), out var dc) ? Math.Clamp(dc, 5, 200) : 24;
var intervalMs = int.TryParse(Environment.GetEnvironmentVariable("EMIT_INTERVAL_MS"), out var iv) ? Math.Clamp(iv, 150, 5000) : 1000;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddMoculi(o =>
{
    o.ServiceName = "fleetstream-telemetry-gen";
    o.Description = "Synthetic GPS telemetry generator with regional bursts";
    o.Url = Environment.GetEnvironmentVariable("MOCULI_URL") is { Length: > 0 } u ? u : "https://api.moculi.com";
    o.Calls = ["fleetstream-ingest-api"];
});
builder.Services.AddMoculiTracePropagation();
builder.Services.AddSyntheticCorrelation();
builder.Services.AddHttpClient("ingest", c => c.BaseAddress = new Uri(ingestUrl));
builder.Services.AddSingleton(new StructuredLoggerOptions { System = "fleetstream", Service = "fleetstream-telemetry-gen" });
builder.Services.AddSingleton<StructuredLogger>();
builder.Services.AddSingleton(new GeneratorConfig(deviceCount, intervalMs));
builder.Services.AddHostedService<TelemetryLoop>();

var host = builder.Build();
await host.RunAsync();

sealed record GeneratorConfig(int DeviceCount, int IntervalMs);

sealed class TelemetryLoop(IHttpClientFactory httpFactory, GeneratorConfig cfg, StructuredLogger log) : BackgroundService
{
    private static readonly string[] Tenants = ["tenant-alpha", "tenant-beta", "tenant-gamma"];
    private static readonly string[] Regions = ["il-central-1", "eu-west-1"];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var client = httpFactory.CreateClient("ingest");
        var devices = Enumerable.Range(1, cfg.DeviceCount).Select(i => new DeviceSim(
            Id: $"UNIT-{i:D3}",
            Tenant: Tenants[i % Tenants.Length],
            Region: Regions[i % Regions.Length],
            Lat: 32.055 + Random.Shared.NextDouble() * 0.05,
            Lng: 34.750 + Random.Shared.NextDouble() * 0.06,
            DLat: (Random.Shared.NextDouble() - 0.5) * 0.0028,
            DLng: (Random.Shared.NextDouble() - 0.5) * 0.0028)).ToList();

        log.Info($"TelemetryGen started devices={cfg.DeviceCount} intervalMs={cfg.IntervalMs}");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                bool burst = false;
                try
                {
                    var activeFaults = await client.GetFromJsonAsync<List<ActiveFault>>("/internal/faults", stoppingToken) ?? [];
                    burst = activeFaults.Any(f => string.Equals(f.FaultType, "lag_spike", StringComparison.OrdinalIgnoreCase));
                }
                catch { }

                var rounds = burst ? 3 : 1;
                for (var r = 0; r < rounds; r++)
                {
                    var batch = new List<TelemetryEvent>(devices.Count);
                    var now = DateTimeOffset.UtcNow;
                    foreach (var d in devices)
                    {
                        d.Step();
                        batch.Add(new TelemetryEvent(
                            DeviceId: d.Id,
                            TenantId: d.Tenant,
                            Region: d.Region,
                            Lat: Math.Round(d.Lat, 5),
                            Lng: Math.Round(d.Lng, 5),
                            SpeedKmh: Math.Round(35 + Random.Shared.NextDouble() * 65, 1),
                            AltitudeM: Math.Round(40 + Random.Shared.NextDouble() * 120, 1),
                            SeqNum: d.Seq,
                            EventTs: now));
                    }

                    using var corr = CorrelationContext.Begin(tenantId: "fleet", region: "multi");
                    using var mocTrace = MoculiTrace.Begin(CorrelationContext.Current?.TraceId);
                    await client.PostAsJsonAsync("/telemetry/batch", batch, stoppingToken);
                }

                await Task.Delay(burst ? Math.Max(200, cfg.IntervalMs / 2) : cfg.IntervalMs, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.Warn($"TelemetryGen publish retry: {ex.Message}");
                await Task.Delay(1500, stoppingToken);
            }
        }
    }

    private sealed class DeviceSim(string Id, string Tenant, string Region, double Lat, double Lng, double DLat, double DLng)
    {
        public string Id { get; } = Id;
        public string Tenant { get; } = Tenant;
        public string Region { get; } = Region;
        public double Lat { get; private set; } = Lat;
        public double Lng { get; private set; } = Lng;
        private double _dLat = DLat;
        private double _dLng = DLng;
        public long Seq { get; private set; }

        public void Step()
        {
            Seq++;
            Lat += _dLat;
            Lng += _dLng;
            if (Lat < 32.045 || Lat > 32.115) _dLat = -_dLat;
            if (Lng < 34.745 || Lng > 34.815) _dLng = -_dLng;
        }
    }
}
