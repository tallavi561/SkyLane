using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Xunit;

namespace Moculi.Tests;

public class IntegrationTests
{
    [Fact]
    public async Task ILoggerCallsReachMoculiWithTheirStructuredValues()
    {
        var fake = new FakeMoculi();
        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders().AddMoculi(o => Configure(o, fake), LogLevel.Information))
            .Build();
        await host.StartAsync();

        var logger = host.Services.GetRequiredService<ILogger<IntegrationTests>>();
        logger.LogDebug("too fine to send");
        logger.LogInformation("Order {OrderId} paid in {Ms} ms", 42, 17);
        using (logger.BeginScope(new Dictionary<string, object?> { ["tenant"] = "acme" }))
            logger.LogCritical(new InvalidOperationException("ledger gone"), "cannot go on");
        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Moculi.Sdk.Transport").LogError("never sent");

        Assert.True(await host.Services.GetRequiredService<MoculiReporter>().FlushAsync());
        await host.StopAsync();

        Assert.Single(fake.Heartbeats); // connected by the host
        Assert.Contains(fake.AllLogs, l => l.GetProperty("attributes").GetProperty("logger.category").GetString() == "Microsoft.Hosting.Lifetime");
        var logs = fake.AllLogs.Where(l => l.GetProperty("attributes").GetProperty("logger.category").GetString() == typeof(IntegrationTests).FullName).ToList();
        Assert.Equal(2, logs.Count);
        Assert.Equal("Order 42 paid in 17 ms", logs[0].GetProperty("rawMessage").GetString());
        Assert.Equal(2, logs[0].GetProperty("logLevel").GetInt32());
        var attributes = logs[0].GetProperty("attributes");
        Assert.Equal("42", attributes.GetProperty("OrderId").GetString());
        Assert.Equal(typeof(IntegrationTests).FullName, attributes.GetProperty("logger.category").GetString());
        Assert.False(attributes.TryGetProperty("{OriginalFormat}", out _));
        Assert.Equal(5, logs[1].GetProperty("logLevel").GetInt32()); // Critical is Fatal
        Assert.Contains("ledger gone", logs[1].GetProperty("rawMessage").GetString());
        Assert.Equal("acme", logs[1].GetProperty("attributes").GetProperty("tenant").GetString());
    }

    [Fact]
    public async Task EveryRequestIsLoggedOnceWithTheRightLevelAndItsTrace()
    {
        var fake = new FakeMoculi();
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web.UseTestServer()
                .ConfigureServices(services => services.AddRouting().AddMoculi(o => Configure(o, fake)))
                .Configure(app =>
                {
                    app.UseMoculi();
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGet("/orders/{id}", (string id) => Results.Ok(new { id }));
                        endpoints.MapGet("/health", () => "ok");
                        endpoints.MapGet("/boom", (HttpContext _) => throw new InvalidOperationException("kaput"));
                        endpoints.MapGet("/trace", () => MoculiTrace.TraceId);
                    });
                }))
            .StartAsync();
        var client = host.GetTestClient();

        var ok = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/orders/7") { Headers = { { "X-Trace-Id", "abc123" } } });
        Assert.Equal("abc123", ok.Headers.GetValues("X-Trace-Id").Single());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/missing")).StatusCode);
        await client.GetAsync("/health");
        await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync("/boom"));
        var traced = await (await client.GetAsync("/trace")).Content.ReadAsStringAsync();

        Assert.True(await host.Services.GetRequiredService<MoculiReporter>().FlushAsync());
        await host.StopAsync();

        var messages = fake.AllLogs.ToDictionary(l => l.GetProperty("rawMessage").GetString()!.Split(' ')[1]);
        Assert.Equal(4, messages.Count); // /health is not logged
        var order = messages["/orders/7"];
        Assert.Matches(@"^GET /orders/7 200 \d+ms$", order.GetProperty("rawMessage").GetString());
        Assert.Equal(2, order.GetProperty("logLevel").GetInt32());
        Assert.Equal("abc123", order.GetProperty("traceId").GetString());
        Assert.Equal("/orders/{id}", order.GetProperty("attributes").GetProperty("http.route").GetString());
        Assert.False(order.TryGetProperty("ip", out _));
        Assert.Equal(3, messages["/missing"].GetProperty("logLevel").GetInt32()); // a caller's mistake is WARN
        Assert.Equal(4, messages["/boom"].GetProperty("logLevel").GetInt32());
        Assert.Contains("kaput", messages["/boom"].GetProperty("rawMessage").GetString());
        Assert.Equal(traced, messages["/trace"].GetProperty("traceId").GetString()); // a new trace when none came in
        Assert.Equal(32, traced.Length);
    }

    [Fact]
    public async Task HttpClientsFromTheFactoryPassTheTraceOn()
    {
        var downstream = new FakeMoculi();
        var services = new ServiceCollection().AddMoculiTracePropagation();
        services.AddHttpClient("ledger").ConfigurePrimaryHttpMessageHandler(() => downstream);
        using var provider = services.BuildServiceProvider();
        var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient("ledger");

        using (MoculiTrace.Begin("t-77"))
            await http.GetAsync("https://ledger.test/entries");

        Assert.Equal("t-77", downstream.Requests.Single().Headers["X-Trace-Id"]);
    }

    [Fact]
    public async Task SerilogEventsReachMoculi()
    {
        var fake = new FakeMoculi();
        var reporter = await TestOptions.ConnectedReporter(fake, o => o.Linger = TimeSpan.FromMilliseconds(200));
        using (var log = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Moculi(reporter).CreateLogger())
        {
            log.Debug("below the sink's minimum");
            log.Warning("Disk {Percent}% full", 91);
            log.ForContext("SourceContext", "Moculi.Sdk").Error("never sent");
            log.Fatal(new Exception("gone"), "stopping");
        }
        await reporter.FlushAsync();
        await reporter.DisconnectAsync();

        var logs = fake.AllLogs;
        Assert.Equal(2, logs.Count);
        Assert.Equal("Disk 91% full", logs[0].GetProperty("rawMessage").GetString());
        Assert.Equal(3, logs[0].GetProperty("logLevel").GetInt32());
        Assert.Equal("91", logs[0].GetProperty("attributes").GetProperty("Percent").GetString());
        Assert.Equal(5, logs[1].GetProperty("logLevel").GetInt32());
    }

    private static void Configure(MoculiOptions o, FakeMoculi fake)
    {
        var t = TestOptions.For(fake);
        o.ServiceName = t.ServiceName;
        o.Url = t.Url;
        o.ApiKey = t.ApiKey;
        o.HttpHandler = fake;
        o.Linger = TimeSpan.FromMilliseconds(20);
        o.HeartbeatInterval = TimeSpan.FromHours(1);
        o.Diagnostics = _ => { };
    }
}
