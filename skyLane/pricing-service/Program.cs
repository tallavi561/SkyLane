// pricing-service: quotes a delivery's price from its distance and estimated flight time.
// Ported from the Node version to .NET on the Moculi SDK (see ../moses-monitoring-skill.md).
using System.Text.Json;
using Moculi;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);

int port = int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var p) ? p : 4002;
builder.WebHost.UseUrls($"http://localhost:{port}");

double baseFee = double.TryParse(Environment.GetEnvironmentVariable("BASE_FEE"), out var bf) ? bf : 15;
double pricePerKm = double.TryParse(Environment.GetEnvironmentVariable("PRICE_PER_KM"), out var pk) ? pk : 3;
double pricePerMinute = double.TryParse(Environment.GetEnvironmentVariable("PRICE_PER_MINUTE"), out var pm) ? pm : 1;

builder.Logging.AddMoculi(o =>
{
    o.ServiceName = "pricing-service";
    o.Description = "Quotes a delivery's price from its distance and estimated flight time";
});

var app = builder.Build();
app.UseMoculi();

app.MapGet("/health", () => new { status = "ok", baseFee, pricePerKm, pricePerMinute });

app.MapPost("/quote", (QuoteRequest req, MoculiReporter moculi) =>
{
    if (req.DistanceKm is null || req.EtaMinutes is null || req.DistanceKm < 0 || req.EtaMinutes < 0)
        return Results.BadRequest(new { error = "distanceKm and etaMinutes must be non-negative numbers" });

    var distanceCost = req.DistanceKm.Value * pricePerKm;
    var timeCost = req.EtaMinutes.Value * pricePerMinute;
    var price = Math.Round((baseFee + distanceCost + timeCost) * 100) / 100;

    moculi.Info("PRICE_QUOTED", new Dictionary<string, object?>
    {
        ["distanceKm"] = req.DistanceKm, ["etaMinutes"] = req.EtaMinutes, ["price"] = price,
    });

    return Results.Ok(new
    {
        price,
        currency = "ILS",
        breakdown = new
        {
            baseFee,
            distanceCost = Math.Round(distanceCost * 100) / 100,
            timeCost = Math.Round(timeCost * 100) / 100,
        },
    });
});

app.Run();

record QuoteRequest(double? DistanceKm, double? EtaMinutes);
