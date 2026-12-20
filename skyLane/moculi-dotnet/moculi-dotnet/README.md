# Moculi for .NET

Send your .NET service's logs, heartbeats and trace ids to [Moculi](https://moculi.com) without
writing any HTTP code. Logging never blocks and never throws: logs go on an in-memory queue, and
what was written in the last 100 ms leaves in one gzip-compressed request.

| Package | What it gives you |
|---|---|
| `Moculi.Client` | `MoculiClient` and `MoculiReporter`: logs, heartbeats, batching, retries, trace ids |
| `Moculi.Extensions.Logging` | `ILogger` goes to Moculi; the host connects and disconnects for you |
| `Moculi.AspNetCore` | One log per request, `X-Trace-Id` in and out |
| `Moculi.Serilog` | A Serilog sink |

.NET 8 or later. MIT licence.

## Configure

Every service needs two settings, one key per environment (create keys in Moculi under
**Settings -> Environments and keys**):

```
MOCULI_URL=https://api.moculi.com
MOCULI_API_KEY=msk_...
```

Keep the key in your secrets, never in code. **Without `MOCULI_API_KEY` nothing is sent**, so
local runs, tests and CI stay quiet. The key decides the project and environment; don't put the
environment in the service name.

## ASP.NET Core

```csharp
using Moculi;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddMoculi(o =>
{
    o.ServiceName = "payments-api";           // the node's name, the same in every environment
    o.Description = "Handles checkout and refunds";
    o.Calls = ["ledger", "user-db"];          // arrows from this service on the Architecture page
});
builder.Services.AddMoculiTracePropagation(); // HttpClients pass X-Trace-Id on

var app = builder.Build();
app.UseMoculi();                              // "POST /checkout 200 142ms" for every request
app.MapPost("/checkout", (ILogger<Program> log) => { log.LogInformation("paid"); return Results.Ok(); });
app.Run();
```

That's all: heartbeats every 30 seconds (with CPU and memory), every `ILogger` call at
Information and up, one log per request (2xx/3xx INFO, 4xx WARN, 5xx ERROR, health checks
skipped), and the same trace id on every log of a request, across services.

Options can also come from configuration (`"Moculi": { "ServiceName": "payments-api" }`) or from
`MOCULI_SERVICE_NAME`.

## Without a host (kafkajs style)

```csharp
var moculi = new MoculiClient(new MoculiOptions { ServiceName = "nightly-export" });
var reporter = moculi.Reporter();

await reporter.ConnectAsync();      // first heartbeat; starts the background sending
reporter.Info("export started", new Dictionary<string, object?> { ["rows"] = 1200 });
reporter.Error("row 17 failed", exception);
await reporter.DisconnectAsync();   // sends what's left, then stops
```

`Trace`, `Debug`, `Info`, `Warn`, `Error`, `Fatal`, or `Log(level, ...)`. **Error and Fatal open
incidents** in Moculi; a single Fatal opens one at once, so keep it for "this service cannot go
on". A caller's mistake (4xx) is Warn, not Error.

`reporter.Status = MoculiStatus.Degraded` changes what the next heartbeat says. `Down` opens an
incident: send it only when the service really can't work, not on a normal shutdown.

## Serilog

```csharp
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .WriteTo.Moculi(reporter)
    .CreateLogger();
```

## Traces

Inside a request handled by `UseMoculi()`, every log carries the request's trace id. Elsewhere,
open one yourself:

```csharp
using (MoculiTrace.Begin(message.Headers["X-Trace-Id"]))   // a consumer continues the producer's trace
{
    reporter.Info("consume orders.created ok");
}
```

When publishing a message, put `MoculiTrace.TraceId` in an `X-Trace-Id` header. If your app uses
OpenTelemetry, its trace id (`Activity.Current`) is used when no Moculi trace is open.

## What happens when things go wrong

| Moculi answers | The reporter |
|---|---|
| unreachable, timeout, 5xx | retries the batch with backoff (`MaxRetries`, default 5), then drops it and counts it in `Stats.Failed` |
| 429, 503 | waits `Retry-After`, keeps the logs |
| 401 (bad or revoked key) | pauses 10 minutes, keeps the logs, writes one warning |
| 400 for some logs | drops those (`Stats.Refused`), sends the rest |
| 413 | splits the batch in two |
| queue full (`QueueCapacity`, default 10,000) | drops the oldest logs (`Stats.Dropped`) |

Problems are written once to standard error (`Diagnostics` to change that), never to Moculi
itself. `ConnectAsync` never throws unless you set `FailFast = true`; then it throws
`MoculiAuthException`, `MoculiUnavailableException`, ... so a misconfigured deployment fails
loudly.

An older Moculi without the batch endpoint is detected on the first request; logs then go one per
request.

## Options

| Option | Default | |
|---|---|---|
| `ServiceName` | required | At most 128 characters |
| `Url` / `ApiKey` | `MOCULI_URL` / `MOCULI_API_KEY` | |
| `Description`, `Calls`, `ProcessName` | | Sent with heartbeats |
| `Linger` | 100 ms | How long logs are gathered before they leave |
| `MaxBatchSize` | 500 | Logs per request (server limit 1,000) |
| `QueueCapacity` | 10,000 | Logs waiting in memory |
| `MaxInFlight` | 4 | Requests at the same time |
| `Compress` | true | gzip |
| `HeartbeatInterval` | 30 s | `TimeSpan.Zero` turns heartbeats off |
| `RequestTimeout` | 10 s | |
| `UseActivityTraceIds` | true | Use OpenTelemetry's trace id when no Moculi trace is open |
| `FailFast` | false | |

## What not to log

The team and the project's AI model read your logs. Never put secrets, tokens, passwords, full
request bodies or personal data in messages or attributes. The client IP is left out of request
logs unless you turn on `UseMoculi(o => o.IncludeClientIp = true)`.

## Building

```
dotnet test sdk/dotnet/Moculi.sln
```

The example service is in `examples/Moculi.Example`.
