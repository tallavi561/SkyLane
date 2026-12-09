// order-service: the delivery order API; assigns drones and prices orders.
// Ported from the Node version to .NET on the Moculi SDK (see ../moses-monitoring-skill.md).
using System.Text.Json;
using System.Text.RegularExpressions;
using Moculi;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);

int port = int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var p) ? p : 4000;
builder.WebHost.UseUrls($"http://localhost:{port}");

var droneFleetUrl = Environment.GetEnvironmentVariable("DRONE_FLEET_URL") ?? "http://localhost:4001";
var pricingUrl = Environment.GetEnvironmentVariable("PRICING_URL") ?? "http://localhost:4002";

// The other services' JSON is camelCase; record properties here are PascalCase, so responses
// need case-insensitive matching (System.Net.Http.Json doesn't inherit ASP.NET Core's own
// camelCase-and-case-insensitive defaults - those only apply to this app's own request binding).
var upstreamJson = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

builder.Logging.AddMoculi(o =>
{
    o.ServiceName = "order-service";
    o.Description = "Delivery order API; assigns drones and prices orders";
    o.Calls = new List<string> { "drone-fleet-service", "pricing-service" };
});

builder.Services.AddMoculiTracePropagation();
builder.Services.AddHttpClient("drone-fleet", c => c.BaseAddress = new Uri(droneFleetUrl));
builder.Services.AddHttpClient("pricing", c => c.BaseAddress = new Uri(pricingUrl));

builder.Services.AddSingleton<RuntimeConfig>();
builder.Services.AddSingleton<OrderStore>();
builder.Services.AddHostedService<OrderTimeoutChecker>();

var app = builder.Build();
app.UseMoculi();

// Serve the frontend (same relative layout as the Node version's express.static).
var frontendRoot = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "frontend");
if (!Directory.Exists(frontendRoot)) frontendRoot = Path.Combine(Directory.GetCurrentDirectory(), "..", "frontend");
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(Path.GetFullPath(frontendRoot)) });
app.UseStaticFiles(new StaticFileOptions { FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(Path.GetFullPath(frontendRoot)) });

app.MapGet("/health", (RuntimeConfig config) => new { status = "ok", config = new { config.ErrorRate } });

// Proxied so the frontend only talks to one origin, and so every poll shows up as a real
// inter-service call for monitoring.
app.MapGet("/drones", async (RuntimeConfig config, IHttpClientFactory httpFactory, MoculiReporter moculi) =>
{
    if (Random.Shared.NextDouble() < config.ErrorRate)
    {
        moculi.Error("ERROR", attributes: new Dictionary<string, object?> { ["message"] = "injected synthetic failure on /drones" });
        return Results.Json(new { error = "synthetic failure (ERROR_RATE injected)" }, statusCode: 500);
    }
    try
    {
        var upstream = await httpFactory.CreateClient("drone-fleet").GetAsync("/drones");
        var body = await upstream.Content.ReadAsStringAsync();
        return Results.Content(body, "application/json", statusCode: (int)upstream.StatusCode);
    }
    catch (HttpRequestException)
    {
        return Results.Json(new { error = "drone-fleet-service unreachable" }, statusCode: 502);
    }
});

app.MapPost("/orders", async (CreateOrderRequest req, OrderStore store, IHttpClientFactory httpFactory, MoculiReporter moculi) =>
{
    if (string.IsNullOrWhiteSpace(req.Name))
        return Results.BadRequest(new { error = "name is required" });
    var name = req.Name.Trim();

    // Intentional bug, for testing Moculi's error/log detection: this regex only allows a single
    // word, so a perfectly good two-word name like "Jane Doe" is rejected once it has a space in
    // it - the Node version never had this restriction. Left in on purpose; don't "fix" it
    // without checking with the project owner first.
    if (!Regex.IsMatch(name, @"^\S+$"))
        return Results.BadRequest(new { error = "invalid name" });

    if (!ValidatePoint(req.Source) || !ValidatePoint(req.Destination))
        return Results.BadRequest(new { error = "source and destination must each be { lat, lng }" });
    var source = req.Source!;
    var destination = req.Destination!;

    var blockedZone = FindRestrictedZone(source) ?? FindRestrictedZone(destination);
    if (blockedZone is not null)
    {
        moculi.Info("ORDER_REJECTED", new Dictionary<string, object?>
        {
            ["name"] = name, ["source"] = source, ["destination"] = destination, ["reason"] = $"inside restricted zone: {blockedZone.Name}",
        });
        return Results.Json(new { error = $"point is inside a no-fly zone: {blockedZone.Name}" }, statusCode: 403);
    }

    var distanceKm = DroneFleetClient.HaversineMeters(source, destination) / 1000;
    double? etaMinutes = null;
    double? price = null;
    try
    {
        var droneFleet = httpFactory.CreateClient("drone-fleet");
        var health = await droneFleet.GetFromJsonAsync<DroneFleetHealth>("/health", upstreamJson);
        var speedKmh = health?.SpeedKmh ?? 0;
        if (speedKmh > 0) etaMinutes = Math.Round(distanceKm / speedKmh * 60 * 10) / 10;

        var pricing = httpFactory.CreateClient("pricing");
        var quoteRes = await pricing.PostAsJsonAsync("/quote", new { distanceKm, etaMinutes });
        if (quoteRes.IsSuccessStatusCode)
        {
            var quote = await quoteRes.Content.ReadFromJsonAsync<QuoteResponse>(upstreamJson);
            price = quote?.Price;
        }
    }
    catch (HttpRequestException ex)
    {
        // Pricing is informational - an order can still be created without it.
        moculi.Error("ERROR", attributes: new Dictionary<string, object?> { ["message"] = $"pricing unavailable: {ex.Message}" });
    }

    var id = store.NextId();
    try
    {
        var droneFleet = httpFactory.CreateClient("drone-fleet");
        var reserveRes = await droneFleet.PostAsJsonAsync("/reserve", new { orderId = id, source, destination });
        var reserveBody = await reserveRes.Content.ReadFromJsonAsync<ReserveResponse>(upstreamJson);
        if (!reserveRes.IsSuccessStatusCode)
        {
            moculi.Info("ORDER_REJECTED", new Dictionary<string, object?>
            {
                ["orderId"] = id, ["name"] = name, ["source"] = source, ["destination"] = destination, ["reason"] = reserveBody?.Error,
            });
            return Results.Json(new { error = reserveBody?.Error }, statusCode: (int)reserveRes.StatusCode);
        }

        var order = new Order
        {
            Id = id,
            Name = name,
            Source = source,
            Destination = destination,
            DroneId = reserveBody!.DroneId!,
            Status = OrderStatus.Assigned,
            DistanceKm = Math.Round(distanceKm * 100) / 100,
            EtaMinutes = etaMinutes,
            Price = price,
        };
        store.Add(order);
        moculi.Info("ORDER_CREATED", new Dictionary<string, object?>
        {
            ["orderId"] = id, ["name"] = order.Name, ["droneId"] = order.DroneId, ["distanceKm"] = order.DistanceKm, ["etaMinutes"] = etaMinutes, ["price"] = price,
        });
        return Results.Json(OrderView.Of(order), statusCode: 201);
    }
    catch (HttpRequestException)
    {
        return Results.Json(new { error = "drone-fleet-service unreachable" }, statusCode: 502);
    }
});

app.MapGet("/orders", (OrderStore store) => store.All().Select(OrderView.Of));

app.MapGet("/orders/{id}", (string id, OrderStore store) =>
{
    var order = store.Get(id);
    return order is null ? Results.NotFound(new { error = "order not found" }) : Results.Ok(OrderView.Of(order));
});

app.MapPost("/orders/{id}/confirm-pickup", async (string id, OrderStore store, IHttpClientFactory httpFactory, MoculiReporter moculi) =>
{
    var order = store.Get(id);
    if (order is null) return Results.NotFound(new { error = "order not found" });

    try
    {
        var droneFleet = httpFactory.CreateClient("drone-fleet");
        var upstream = await droneFleet.PostAsync($"/drones/{order.DroneId}/confirm-pickup", null);
        if (!upstream.IsSuccessStatusCode)
        {
            var body = await upstream.Content.ReadAsStringAsync();
            return Results.Content(body, "application/json", statusCode: (int)upstream.StatusCode);
        }

        order.Status = OrderStatus.InTransit;
        moculi.Info("ORDER_PICKED_UP", new Dictionary<string, object?> { ["orderId"] = order.Id, ["droneId"] = order.DroneId });
        return Results.Ok(OrderView.Of(order));
    }
    catch (HttpRequestException)
    {
        return Results.Json(new { error = "drone-fleet-service unreachable" }, statusCode: 502);
    }
});

app.MapPost("/orders/{id}/confirm-delivery", async (string id, OrderStore store, IHttpClientFactory httpFactory, MoculiReporter moculi) =>
{
    var order = store.Get(id);
    if (order is null) return Results.NotFound(new { error = "order not found" });

    try
    {
        var droneFleet = httpFactory.CreateClient("drone-fleet");
        var upstream = await droneFleet.PostAsync($"/drones/{order.DroneId}/confirm-delivery", null);
        if (!upstream.IsSuccessStatusCode)
        {
            var body = await upstream.Content.ReadAsStringAsync();
            return Results.Content(body, "application/json", statusCode: (int)upstream.StatusCode);
        }

        order.Status = OrderStatus.Completed;
        moculi.Info("ORDER_DELIVERED", new Dictionary<string, object?> { ["orderId"] = order.Id, ["droneId"] = order.DroneId });
        return Results.Ok(OrderView.Of(order));
    }
    catch (HttpRequestException)
    {
        return Results.Json(new { error = "drone-fleet-service unreachable" }, statusCode: 502);
    }
});

app.MapPost("/config", (ConfigRequest req, RuntimeConfig config) =>
{
    if (req.ErrorRate is not null) config.ErrorRate = req.ErrorRate.Value;
    return new { config.ErrorRate };
});

app.Run();

static bool ValidatePoint(Point? point) => point is not null && double.IsFinite(point.Lat) && double.IsFinite(point.Lng);

static RestrictedZone? FindRestrictedZone(Point point) =>
    RestrictedZones.All.FirstOrDefault(zone => DroneFleetClient.HaversineMeters(point, new Point(zone.Lat, zone.Lng)) <= zone.RadiusM);

record Point(double Lat, double Lng);

record RestrictedZone(string Name, double Lat, double Lng, double RadiusM);

static class RestrictedZones
{
    // Orders whose source or destination falls inside one of these are rejected.
    public static readonly RestrictedZone[] All =
    {
        new("Ben Gurion Airport (LLBG)", 32.0055, 34.8854, 8000),
        new("Military Zone - Palmachim", 31.8961, 34.6906, 5000),
    };
}

static class DroneFleetClient
{
    public static double HaversineMeters(Point a, Point b)
    {
        const double r = 6371000;
        double ToRad(double deg) => deg * Math.PI / 180;
        var dLat = ToRad(b.Lat - a.Lat);
        var dLng = ToRad(b.Lng - a.Lng);
        var sinDLat = Math.Sin(dLat / 2);
        var sinDLng = Math.Sin(dLng / 2);
        var h = sinDLat * sinDLat + Math.Cos(ToRad(a.Lat)) * Math.Cos(ToRad(b.Lat)) * sinDLng * sinDLng;
        return 2 * r * Math.Asin(Math.Sqrt(h));
    }
}

record CreateOrderRequest(string? Name, Point? Source, Point? Destination);

record ConfigRequest(double? ErrorRate);

record DroneFleetHealth(string? Status, int? FleetSize, double? SpeedKmh);

record QuoteResponse(double? Price, string? Currency);

record ReserveResponse(string? DroneId, string? Error);

/// <summary>
/// Order status strings - kept identical to the Node version's, because the frontend compares
/// against them literally.
/// </summary>
static class OrderStatus
{
    public const string Assigned = "assigned";
    public const string InTransit = "in_transit";
    public const string Completed = "completed";
    public const string TimedOut = "timed_out";
}

sealed class Order
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required Point Source { get; init; }
    public required Point Destination { get; init; }
    public required string DroneId { get; set; }
    public required string Status { get; set; }
    public double DistanceKm { get; init; }
    public double? EtaMinutes { get; init; }
    public double? Price { get; init; }
}

record OrderView(string Id, string Name, Point Source, Point Destination, string DroneId, string Status, double DistanceKm, double? EtaMinutes, double? Price)
{
    public static OrderView Of(Order o) => new(o.Id, o.Name, o.Source, o.Destination, o.DroneId, o.Status, o.DistanceKm, o.EtaMinutes, o.Price);
}

sealed class RuntimeConfig
{
    public double ErrorRate { get; set; } = double.TryParse(Environment.GetEnvironmentVariable("ERROR_RATE"), out var r) ? r : 0.03;
}

sealed class OrderStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Order> _orders = new();
    private int _nextId = 1;

    public string NextId()
    {
        lock (_lock) return $"ORDER-{_nextId++}";
    }

    public void Add(Order order)
    {
        lock (_lock) _orders[order.Id] = order;
    }

    public Order? Get(string id)
    {
        lock (_lock) return _orders.GetValueOrDefault(id);
    }

    public List<Order> All()
    {
        lock (_lock) return _orders.Values.ToList();
    }
}

/// <summary>
/// drone-fleet-service gives up on an unconfirmed pickup/delivery on its own (see
/// INPUT_TIMEOUT_MS there) and sends the drone home. This periodically notices that - the drone
/// no longer references the order - and marks the order accordingly, so its confirm button
/// doesn't linger forever.
/// </summary>
sealed class OrderTimeoutChecker(OrderStore store, IHttpClientFactory httpFactory, MoculiReporter moculi) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);
    private static readonly JsonSerializerOptions UpstreamJson = new() { PropertyNameCaseInsensitive = true };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await CheckForTimedOutOrders();
        }
    }

    private async Task CheckForTimedOutOrders()
    {
        var pending = store.All().Where(o => o.Status == OrderStatus.Assigned || o.Status == OrderStatus.InTransit).ToList();
        if (pending.Count == 0) return;

        try
        {
            var drones = await httpFactory.CreateClient("drone-fleet").GetFromJsonAsync<List<DroneRef>>("/drones", UpstreamJson);
            if (drones is null) return;
            var dronesById = drones.ToDictionary(d => d.Id);

            foreach (var order in pending)
            {
                if (!dronesById.TryGetValue(order.DroneId, out var drone) || drone.OrderId != order.Id)
                {
                    order.Status = OrderStatus.TimedOut;
                    moculi.Warn("ORDER_TIMED_OUT", new Dictionary<string, object?> { ["orderId"] = order.Id, ["droneId"] = order.DroneId });
                }
            }
        }
        catch (HttpRequestException)
        {
            // drone-fleet-service unreachable - try again on the next tick.
        }
    }

    private record DroneRef(string Id, string? OrderId);
}
