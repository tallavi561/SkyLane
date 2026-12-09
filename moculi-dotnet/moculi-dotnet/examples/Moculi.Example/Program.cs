// A small ASP.NET Core service wired into Moculi. Run it with:
//
//   MOCULI_URL=https://api.moculi.com MOCULI_API_KEY=msk_... dotnet run
//
// Without MOCULI_API_KEY it still runs; Moculi reporting is simply off.
using Moculi;

var builder = WebApplication.CreateBuilder(args);

// ILogger output, heartbeats and the reporter's lifetime, all from one line.
builder.Logging.AddMoculi(options =>
{
    options.ServiceName = "example-api";
    options.Description = "Moculi's .NET example: takes orders and records them in the ledger";
    options.Calls = new List<string> { "ledger" };
});

// Calls made with IHttpClientFactory pass the trace id on (X-Trace-Id).
builder.Services.AddMoculiTracePropagation();
builder.Services.AddHttpClient("ledger", http => http.BaseAddress = new Uri(builder.Configuration["LedgerUrl"] ?? "http://localhost:5100"));

var app = builder.Build();

// One log per request: "POST /orders 201 12ms", with the trace id.
app.UseMoculi();

app.MapGet("/health", () => "ok"); // not logged

app.MapPost("/orders", async (Order order, IHttpClientFactory http, ILogger<Program> log, MoculiReporter moculi) =>
{
    if (order.Amount <= 0)
        return Results.BadRequest(new { error = "amount must be positive" }); // logged as WARN

    log.LogInformation("Order {OrderId} for {Amount} received", order.Id, order.Amount);
    moculi.Info("order accepted", new Dictionary<string, object?> { ["order.id"] = order.Id });

    try
    {
        await http.CreateClient("ledger").PostAsJsonAsync("/entries", order);
    }
    catch (HttpRequestException e)
    {
        log.LogError(e, "Ledger unreachable for order {OrderId}", order.Id); // counted for incidents
        moculi.Status = MoculiStatus.Degraded;
        return Results.StatusCode(503);
    }
    moculi.Status = MoculiStatus.Up;
    return Results.Created($"/orders/{order.Id}", order);
});

app.Run();

record Order(string Id, decimal Amount);
