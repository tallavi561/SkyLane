using System.Net.Http.Json;
using IntelliPipe.Contracts;
using Moculi;
using Synthetic.Common;

var gatewayUrl = Environment.GetEnvironmentVariable("GATEWAY_URL") ?? "http://localhost:4200";
var intervalMs = int.TryParse(Environment.GetEnvironmentVariable("LOAD_INTERVAL_MS"), out var iv) ? Math.Clamp(iv, 300, 10_000) : 1400;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddMoculi(o =>
{
    o.ServiceName = "intellipipe-load-gen";
    o.Description = "Synthetic client load generator sending mixed small/large requests with tenantId and idempotencyKey";
    o.Url = Environment.GetEnvironmentVariable("MOCULI_URL") is { Length: > 0 } u ? u : "https://api.moculi.com";
    o.Calls = ["intellipipe-api-gateway"];
});
builder.Services.AddMoculiTracePropagation();
builder.Services.AddSyntheticCorrelation();
builder.Services.AddHttpClient("gateway", c => { c.BaseAddress = new Uri(gatewayUrl); c.Timeout = TimeSpan.FromSeconds(10); });
builder.Services.AddSingleton(new StructuredLoggerOptions { System = "intellipipe", Service = "intellipipe-load-gen" });
builder.Services.AddSingleton<StructuredLogger>();
builder.Services.AddSingleton(new LoadConfig(intervalMs));
builder.Services.AddHostedService<LoadLoop>();

var host = builder.Build();
await host.RunAsync();

sealed record LoadConfig(int IntervalMs);

sealed class LoadLoop(IHttpClientFactory httpFactory, LoadConfig cfg, StructuredLogger log) : BackgroundService
{
    private static readonly string[] Tenants = ["tenant-alpha", "tenant-beta", "tenant-gamma"];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var gw = httpFactory.CreateClient("gateway");
        log.Info($"IntelliPipe LoadGen started intervalMs={cfg.IntervalMs}");

        while (!stoppingToken.IsCancellationRequested)
        {
            var tenant = Tenants[Random.Shared.Next(Tenants.Length)];
            var size = Random.Shared.NextDouble() < 0.35 ? "large" : "small";
            var req = new PipelineRequest(tenant, size, Guid.NewGuid().ToString("N")[..12]);

            using var corr = CorrelationContext.Begin(tenantId: tenant, region: "il-central-1");
            using var mocTrace = MoculiTrace.Begin(CorrelationContext.Current?.TraceId);
            try
            {
                using var res = await gw.PostAsJsonAsync("/process", req, stoppingToken);
                if (!res.IsSuccessStatusCode)
                    log.Warn($"LOADGEN_NON_200 status={(int)res.StatusCode} tenant={tenant} size={size}");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.Warn($"LOADGEN_ERROR tenant={tenant}: {ex.Message}");
            }

            await Task.Delay(cfg.IntervalMs, stoppingToken);
        }
    }
}
