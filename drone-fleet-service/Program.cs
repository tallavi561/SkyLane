// drone-fleet-service: owns the drone fleet's live state and movement simulation.
// Ported from the Node version to .NET on the Moculi SDK (see ../moses-monitoring-skill.md).
using System.Text.Json;
using Moculi;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);

int port = int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var p) ? p : 4001;
builder.WebHost.UseUrls($"http://localhost:{port}");

builder.Logging.AddMoculi(o =>
{
    o.ServiceName = "drone-fleet-service";
    o.Description = "Owns the drone fleet's live state and movement simulation";
});

builder.Services.AddSingleton(new FleetOptions(
    FleetSize: int.TryParse(Environment.GetEnvironmentVariable("FLEET_SIZE"), out var fs) ? fs : 10,
    SpeedKmh: double.TryParse(Environment.GetEnvironmentVariable("SPEED_KMH"), out var sk) ? sk : 5000,
    InputWarningMs: int.TryParse(Environment.GetEnvironmentVariable("INPUT_WARNING_MS"), out var iw) ? iw : 15000,
    InputTimeoutMs: int.TryParse(Environment.GetEnvironmentVariable("INPUT_TIMEOUT_MS"), out var it) ? it : 30000));
builder.Services.AddSingleton<DroneFleet>();
builder.Services.AddHostedService<DroneFleetTicker>();

var app = builder.Build();
app.UseMoculi();

app.MapGet("/health", (FleetOptions o) => new { status = "ok", fleetSize = o.FleetSize, speedKmh = o.SpeedKmh });

app.MapGet("/drones", (DroneFleet fleet) => fleet.PublicView());

app.MapPost("/reserve", (ReserveRequest req, DroneFleet fleet, MoculiReporter moculi) =>
{
    if (req.OrderId is null || req.Source is null || req.Destination is null)
        return Results.BadRequest(new { error = "orderId, source and destination are required" });

    var drone = fleet.Reserve(req.OrderId, req.Source, req.Destination);
    if (drone is null)
        return Results.Conflict(new { error = "no drones available" });

    moculi.Info("DRONE_ASSIGNED", new Dictionary<string, object?>
    {
        ["droneId"] = drone.Id, ["orderId"] = req.OrderId, ["source"] = req.Source, ["destination"] = req.Destination,
    });
    return Results.Created($"/drones/{drone.Id}", new { droneId = drone.Id });
});

app.MapPost("/drones/{id}/confirm-pickup", (string id, DroneFleet fleet, MoculiReporter moculi) =>
{
    var (ok, error, drone) = fleet.ConfirmPickup(id);
    if (drone is null) return Results.NotFound(new { error });
    if (!ok) return Results.Conflict(new { error });

    moculi.Info("DRONE_PICKED_UP", new Dictionary<string, object?> { ["droneId"] = drone.Id, ["orderId"] = drone.OrderId });
    return Results.Ok(new { status = "ok" });
});

app.MapPost("/drones/{id}/confirm-delivery", (string id, DroneFleet fleet, MoculiReporter moculi) =>
{
    var (ok, error, drone) = fleet.ConfirmDelivery(id);
    if (drone is null) return Results.NotFound(new { error });
    if (!ok) return Results.Conflict(new { error });

    moculi.Info("DRONE_DELIVERED", new Dictionary<string, object?> { ["droneId"] = drone.Id, ["orderId"] = drone.OrderId });
    return Results.Ok(new { status = "ok" });
});

app.Run();

record FleetOptions(int FleetSize, double SpeedKmh, int InputWarningMs, int InputTimeoutMs);

record Point(double Lat, double Lng);

record ReserveRequest(string? OrderId, Point? Source, Point? Destination);

/// <summary>
/// Drone status strings - kept identical to the Node version's (lowercase, snake_case), because
/// the frontend compares against them literally.
/// </summary>
static class DroneStatus
{
    public const string Idle = "idle";
    public const string ToPickup = "to_pickup";
    public const string AwaitingPickup = "awaiting_pickup";
    public const string ToDestination = "to_destination";
    public const string AwaitingDelivery = "awaiting_delivery";
    public const string ReturningHome = "returning_home";
}

sealed class Drone
{
    public required string Id { get; init; }
    public required Point Home { get; init; }
    public double Lat { get; set; }
    public double Lng { get; set; }
    public string Status { get; set; } = DroneStatus.Idle;
    public Point? Target { get; set; }
    public string? OrderId { get; set; }
    public Point? PendingDestination { get; set; }
    public DateTimeOffset? AwaitingSince { get; set; }
    public bool InputWarning { get; set; }
}

/// <summary>What <c>GET /drones</c> returns - the Node version's public fields (no pendingDestination/awaitingSince).</summary>
record DroneView(string Id, Point Home, double Lat, double Lng, string Status, Point? Target, string? OrderId, bool InputWarning)
{
    public static DroneView Of(Drone d) => new(d.Id, d.Home, d.Lat, d.Lng, d.Status, d.Target, d.OrderId, d.InputWarning);
}

/// <summary>The fleet's state and the operations the API exposes. Movement/timeout ticking lives in <see cref="DroneFleetTicker"/>.</summary>
sealed class DroneFleet
{
    public const double ArrivalThresholdM = 150;
    private static readonly (double MinLat, double MaxLat, double MinLng, double MaxLng) Bounds = (29.5, 33.3, 34.2, 35.9);

    private readonly object _lock = new();
    private readonly List<Drone> _drones;
    public FleetOptions Options { get; }

    public DroneFleet(FleetOptions options)
    {
        Options = options;
        var rng = Random.Shared;
        _drones = Enumerable.Range(1, options.FleetSize).Select(i =>
        {
            var home = RandomPointInBounds(rng);
            return new Drone { Id = $"DRONE-{i}", Home = home, Lat = home.Lat, Lng = home.Lng };
        }).ToList();
    }

    private static Point RandomPointInBounds(Random rng) => new(
        Bounds.MinLat + rng.NextDouble() * (Bounds.MaxLat - Bounds.MinLat),
        Bounds.MinLng + rng.NextDouble() * (Bounds.MaxLng - Bounds.MinLng));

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

    public List<DroneView> PublicView()
    {
        lock (_lock) return _drones.Select(DroneView.Of).ToList();
    }

    public Drone? Reserve(string orderId, Point source, Point destination)
    {
        lock (_lock)
        {
            Drone? nearest = null;
            var nearestDist = double.PositiveInfinity;
            foreach (var d in _drones)
            {
                if (d.Status != DroneStatus.Idle) continue;
                var dist = HaversineMeters(new Point(d.Lat, d.Lng), source);
                if (dist < nearestDist) { nearest = d; nearestDist = dist; }
            }
            if (nearest is null) return null;

            nearest.Status = DroneStatus.ToPickup;
            nearest.Target = source;
            nearest.OrderId = orderId;
            nearest.PendingDestination = destination;
            return nearest;
        }
    }

    public (bool Ok, string? Error, Drone? Drone) ConfirmPickup(string droneId)
    {
        lock (_lock)
        {
            var drone = _drones.FirstOrDefault(d => d.Id == droneId);
            if (drone is null) return (false, "drone not found", null);
            if (drone.Status != DroneStatus.AwaitingPickup)
                return (false, $"drone is not awaiting pickup (status: {drone.Status})", drone);

            drone.Status = DroneStatus.ToDestination;
            drone.Target = drone.PendingDestination;
            drone.PendingDestination = null;
            drone.AwaitingSince = null;
            drone.InputWarning = false;
            return (true, null, drone);
        }
    }

    public (bool Ok, string? Error, Drone? Drone) ConfirmDelivery(string droneId)
    {
        lock (_lock)
        {
            var drone = _drones.FirstOrDefault(d => d.Id == droneId);
            if (drone is null) return (false, "drone not found", null);
            if (drone.Status != DroneStatus.AwaitingDelivery)
                return (false, $"drone is not awaiting delivery (status: {drone.Status})", drone);

            SendHome(drone);
            return (true, null, drone);
        }
    }

    public static void SendHome(Drone drone)
    {
        drone.Status = DroneStatus.ReturningHome;
        drone.Target = drone.Home;
        drone.OrderId = null;
        drone.PendingDestination = null;
        drone.AwaitingSince = null;
        drone.InputWarning = false;
    }

    /// <summary>Snapshot of the drones for the ticker to move/check, under the lock, without exposing the list itself.</summary>
    public void ForEachDrone(Action<Drone> action)
    {
        lock (_lock)
        {
            foreach (var d in _drones) action(d);
        }
    }
}

/// <summary>Moves every drone and expires unconfirmed pickups/deliveries, once a second - the Node version's two setIntervals merged into one.</summary>
sealed class DroneFleetTicker(DroneFleet fleet, MoculiReporter moculi) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            fleet.ForEachDrone(drone =>
            {
                MoveDrone(drone);
                CheckInputTimeout(drone);
            });
        }
    }

    private void MoveDrone(Drone drone)
    {
        if (drone.Target is null) return;

        var here = new Point(drone.Lat, drone.Lng);
        var remainingM = DroneFleet.HaversineMeters(here, drone.Target);
        if (remainingM <= DroneFleet.ArrivalThresholdM)
        {
            drone.Lat = drone.Target.Lat;
            drone.Lng = drone.Target.Lng;
            var arrivedStatus = drone.Status;
            drone.Target = null;

            if (arrivedStatus == DroneStatus.ToPickup)
            {
                drone.Status = DroneStatus.AwaitingPickup;
                drone.AwaitingSince = DateTimeOffset.UtcNow;
                moculi.Info("DRONE_ARRIVED_PICKUP", new Dictionary<string, object?> { ["droneId"] = drone.Id, ["orderId"] = drone.OrderId });
            }
            else if (arrivedStatus == DroneStatus.ToDestination)
            {
                drone.Status = DroneStatus.AwaitingDelivery;
                drone.AwaitingSince = DateTimeOffset.UtcNow;
                moculi.Info("DRONE_ARRIVED_DESTINATION", new Dictionary<string, object?> { ["droneId"] = drone.Id, ["orderId"] = drone.OrderId });
            }
            else if (arrivedStatus == DroneStatus.ReturningHome)
            {
                drone.Status = DroneStatus.Idle;
                moculi.Info("DRONE_RETURNED_HOME", new Dictionary<string, object?> { ["droneId"] = drone.Id });
            }
            return;
        }

        var stepM = fleet.Options.SpeedKmh * 1000 / 3600 * Tick.TotalSeconds;
        var fraction = Math.Min(stepM / remainingM, 1);
        drone.Lat += (drone.Target.Lat - drone.Lat) * fraction;
        drone.Lng += (drone.Target.Lng - drone.Lng) * fraction;
    }

    private void CheckInputTimeout(Drone drone)
    {
        if (drone.Status != DroneStatus.AwaitingPickup && drone.Status != DroneStatus.AwaitingDelivery) return;
        if (drone.AwaitingSince is null) return;

        var waitedMs = (DateTimeOffset.UtcNow - drone.AwaitingSince.Value).TotalMilliseconds;

        if (waitedMs >= fleet.Options.InputTimeoutMs)
        {
            moculi.Warn("DRONE_INPUT_TIMEOUT", new Dictionary<string, object?>
            {
                ["droneId"] = drone.Id, ["orderId"] = drone.OrderId, ["status"] = drone.Status, ["waitedMs"] = waitedMs,
            });
            DroneFleet.SendHome(drone);
            return;
        }

        if (waitedMs >= fleet.Options.InputWarningMs && !drone.InputWarning)
        {
            drone.InputWarning = true;
            moculi.Warn("DRONE_INPUT_WARNING", new Dictionary<string, object?>
            {
                ["droneId"] = drone.Id, ["orderId"] = drone.OrderId, ["status"] = drone.Status, ["waitedMs"] = waitedMs,
            });
        }
    }
}
