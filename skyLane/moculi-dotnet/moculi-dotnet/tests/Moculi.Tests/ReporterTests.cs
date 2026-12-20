using System.Diagnostics;
using System.Net;
using Xunit;

namespace Moculi.Tests;

public class ReporterTests
{
    [Fact]
    public async Task WithoutAKeyNothingIsSentAndNothingThrows()
    {
        var fake = new FakeMoculi();
        var messages = new List<string>();
        var previous = Environment.GetEnvironmentVariable("MOCULI_API_KEY");
        Environment.SetEnvironmentVariable("MOCULI_API_KEY", null);
        try
        {
            var client = new MoculiClient(TestOptions.For(fake, o => { o.ApiKey = null; o.Url = null; o.Diagnostics = messages.Add; }));
            var reporter = client.Reporter();
            await reporter.ConnectAsync();
            reporter.Error("boom");
            Assert.True(await reporter.FlushAsync());
            await reporter.DisconnectAsync();

            Assert.False(client.Enabled);
            Assert.Empty(fake.Requests);
            Assert.Contains(messages, m => m.Contains("MOCULI_API_KEY"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MOCULI_API_KEY", previous);
        }
    }

    [Fact]
    public void OptionsThatCannotWorkAreRefusedAtOnce()
    {
        var fake = new FakeMoculi();
        Assert.Throws<ArgumentException>(() => new MoculiClient(TestOptions.For(fake, o => o.ServiceName = "")));
        Assert.Throws<ArgumentException>(() => new MoculiClient(TestOptions.For(fake, o => o.ServiceName = new string('a', 129))));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MoculiClient(TestOptions.For(fake, o => o.MaxBatchSize = 1001)));
    }

    [Fact]
    public async Task ConnectSendsAHeartbeatWithTheServiceAndItsCalls()
    {
        var fake = new FakeMoculi();
        var reporter = await TestOptions.ConnectedReporter(fake, o =>
        {
            o.Description = "Handles checkout";
            o.Calls = new List<string> { "ledger", "user-db", "ledger" };
        });
        await reporter.SendHeartbeatAsync();
        await reporter.DisconnectAsync();

        Assert.Equal(2, fake.Heartbeats.Count);
        var first = fake.Heartbeats[0];
        Assert.Equal("/api/v1/process/heartbeat", first.Path);
        Assert.Equal("msk_test", first.Headers["X-Api-Key"]);
        Assert.Equal("payments-api", first.Json.GetProperty("serviceName").GetString());
        Assert.Equal("UP", first.Json.GetProperty("status").GetString());
        Assert.Equal("Handles checkout", first.Json.GetProperty("description").GetString());
        Assert.Equal(new[] { "ledger", "user-db" }, first.Json.GetProperty("calls").EnumerateArray().Select(c => c.GetString()));
        Assert.True(first.Json.GetProperty("memoryMb").GetDouble() > 0);
        Assert.False(first.Json.TryGetProperty("cpuPercent", out _)); // nothing to compare with yet
        Assert.True(fake.Heartbeats[1].Json.GetProperty("cpuPercent").GetDouble() >= 0);
    }

    [Fact]
    public async Task TheStatusIsWhatTheServiceSays()
    {
        var fake = new FakeMoculi();
        var reporter = await TestOptions.ConnectedReporter(fake);
        reporter.Status = MoculiStatus.Degraded;
        await reporter.SendHeartbeatAsync();
        await reporter.DisconnectAsync();
        Assert.Equal("DEGRADED", fake.Heartbeats[^1].Json.GetProperty("status").GetString());
    }

    [Fact]
    public async Task LogsGoOutTogetherGzippedWithEveryField()
    {
        var fake = new FakeMoculi();
        var reporter = await TestOptions.ConnectedReporter(fake, o => o.Linger = TimeSpan.FromMilliseconds(200));
        reporter.Info("POST /checkout 200 142ms", new Dictionary<string, object?> { ["http.route"] = "/checkout", ["http.status_code"] = 200 });
        reporter.Warn("slow");
        reporter.Error("failed", new InvalidOperationException("db down"));
        Assert.True(await reporter.FlushAsync());
        await reporter.DisconnectAsync();

        var request = Assert.Single(fake.LogRequests);
        Assert.Equal("/api/v1/logs/batch", request.Path);
        Assert.Equal("gzip", request.Headers["Content-Encoding"]);
        var logs = request.Logs;
        Assert.Equal(3, logs.Count);
        Assert.Equal("payments-api", logs[0].GetProperty("serviceName").GetString());
        Assert.Equal(2, logs[0].GetProperty("logLevel").GetInt32());
        Assert.Equal("POST /checkout 200 142ms", logs[0].GetProperty("rawMessage").GetString());
        Assert.Equal("200", logs[0].GetProperty("attributes").GetProperty("http.status_code").GetString());
        Assert.EndsWith("Z", logs[0].GetProperty("timestamp").GetString());
        Assert.Equal(3, logs[1].GetProperty("logLevel").GetInt32());
        Assert.Equal(4, logs[2].GetProperty("logLevel").GetInt32());
        Assert.Contains("db down", logs[2].GetProperty("rawMessage").GetString());
        Assert.Equal(3, reporter.Stats.Sent);
    }

    [Fact]
    public async Task CompressionCanBeTurnedOff()
    {
        var fake = new FakeMoculi();
        var reporter = await TestOptions.ConnectedReporter(fake, o => o.Compress = false);
        reporter.Info("plain");
        await reporter.FlushAsync();
        await reporter.DisconnectAsync();
        Assert.False(fake.LogRequests[0].Headers.ContainsKey("Content-Encoding"));
    }

    [Fact]
    public async Task ABatchNeverHoldsMoreThanTheBatchSize()
    {
        var fake = new FakeMoculi();
        var reporter = await TestOptions.ConnectedReporter(fake, o => { o.MaxBatchSize = 2; o.Linger = TimeSpan.FromMilliseconds(300); });
        for (int i = 0; i < 5; i++) reporter.Info("log " + i);
        Assert.True(await reporter.FlushAsync());
        await reporter.DisconnectAsync();

        Assert.All(fake.LogRequests, r => Assert.True(r.Logs.Count <= 2));
        Assert.Equal(Enumerable.Range(0, 5).Select(i => "log " + i).OrderBy(s => s),
            fake.AllLogs.Select(l => l.GetProperty("rawMessage").GetString()).OrderBy(s => s));
    }

    [Fact]
    public async Task AnOlderMoculiWithoutBatchesGetsOneLogPerRequest()
    {
        var fake = new FakeMoculi
        {
            Respond = r => r.Path.EndsWith("/batch") ? FakeMoculi.Status(HttpStatusCode.NotFound) : FakeMoculi.Accepted(r),
        };
        var reporter = await TestOptions.ConnectedReporter(fake);
        reporter.Info("a");
        reporter.Info("b");
        await reporter.FlushAsync();
        reporter.Info("c");
        await reporter.FlushAsync();
        await reporter.DisconnectAsync();

        Assert.Single(fake.LogRequests, r => r.Path.EndsWith("/batch")); // asked once, then remembered
        Assert.Equal(new[] { "a", "b", "c" }, fake.LogRequests.Where(r => r.Path == "/api/v1/logs")
            .Select(r => r.Json.GetProperty("rawMessage").GetString()));
        Assert.Equal(3, reporter.Stats.Sent);
    }

    [Fact]
    public async Task AnUnavailableMoculiIsRetriedUntilItAnswers()
    {
        int calls = 0;
        var fake = new FakeMoculi
        {
            Respond = r => r.Path.Contains("/logs") && Interlocked.Increment(ref calls) <= 2
                ? FakeMoculi.Status(HttpStatusCode.BadGateway)
                : FakeMoculi.Accepted(r),
        };
        var reporter = await TestOptions.ConnectedReporter(fake);
        reporter.Info("keep me");
        Assert.True(await reporter.FlushAsync(TimeSpan.FromSeconds(10)));
        await reporter.DisconnectAsync();

        Assert.Equal(3, fake.LogRequests.Count);
        Assert.Equal(1, reporter.Stats.Sent);
        Assert.Equal(0, reporter.Stats.Failed);
    }

    [Fact]
    public async Task AfterTheLastRetryTheBatchIsCountedAsFailed()
    {
        var fake = new FakeMoculi { Respond = r => r.Path.Contains("/logs") ? FakeMoculi.Status(HttpStatusCode.InternalServerError) : FakeMoculi.Accepted(r) };
        var messages = new List<string>();
        var reporter = await TestOptions.ConnectedReporter(fake, o => { o.MaxRetries = 1; o.Diagnostics = m => { lock (messages) messages.Add(m); }; });
        reporter.Info("lost");
        await TestOptions.Eventually(() => reporter.Stats.Failed == 1);
        await reporter.DisconnectAsync();

        Assert.Equal(2, fake.LogRequests.Count);
        Assert.Equal(0, reporter.Stats.Pending);
        Assert.Contains(messages, m => m.Contains("gave up"));
    }

    [Fact]
    public async Task TooManyRequestsWaitsForRetryAfter()
    {
        int calls = 0;
        var fake = new FakeMoculi
        {
            Respond = r => r.Path.Contains("/logs") && Interlocked.Increment(ref calls) == 1
                ? FakeMoculi.Status(HttpStatusCode.TooManyRequests, retryAfter: TimeSpan.FromSeconds(1))
                : FakeMoculi.Accepted(r),
        };
        var reporter = await TestOptions.ConnectedReporter(fake);
        reporter.Info("later");
        Assert.True(await reporter.FlushAsync(TimeSpan.FromSeconds(10)));
        await reporter.DisconnectAsync();

        var tries = fake.LogRequests;
        Assert.Equal(2, tries.Count);
        Assert.True(tries[1].At - tries[0].At >= TimeSpan.FromMilliseconds(900));
    }

    [Fact]
    public async Task RefusedLogsAreDroppedAndLogsTheQueueCouldNotTakeAreSentAgain()
    {
        int calls = 0;
        var fake = new FakeMoculi
        {
            Respond = r =>
            {
                if (!r.Path.EndsWith("/batch")) return FakeMoculi.Accepted(r);
                return Interlocked.Increment(ref calls) == 1
                    ? FakeMoculi.Status(HttpStatusCode.Accepted,
                        "{\"accepted\":1,\"rejected\":[{\"index\":1,\"status\":400,\"message\":\"logLevel: bad\"},{\"index\":2,\"status\":503,\"message\":\"full\"}]}")
                    : FakeMoculi.Accepted(r);
            },
        };
        var messages = new List<string>();
        var reporter = await TestOptions.ConnectedReporter(fake, o => { o.Linger = TimeSpan.FromMilliseconds(200); o.Diagnostics = m => { lock (messages) messages.Add(m); }; });
        reporter.Info("ok");
        reporter.Info("bad");
        reporter.Info("again");
        Assert.True(await reporter.FlushAsync(TimeSpan.FromSeconds(10)));
        await reporter.DisconnectAsync();

        Assert.Equal(2, fake.LogRequests.Count);
        Assert.Equal("again", Assert.Single(fake.LogRequests[1].Logs).GetProperty("rawMessage").GetString());
        Assert.Equal(2, reporter.Stats.Sent);
        Assert.Equal(1, reporter.Stats.Refused);
        Assert.Contains(messages, m => m.Contains("logLevel: bad"));
    }

    [Fact]
    public async Task ABatchTooLargeIsSplit()
    {
        var fake = new FakeMoculi
        {
            Respond = r => r.Path.EndsWith("/batch") && r.Logs.Count > 2
                ? FakeMoculi.Status(HttpStatusCode.RequestEntityTooLarge)
                : FakeMoculi.Accepted(r),
        };
        var reporter = await TestOptions.ConnectedReporter(fake, o => o.Linger = TimeSpan.FromMilliseconds(200));
        for (int i = 0; i < 6; i++) reporter.Info("log " + i);
        Assert.True(await reporter.FlushAsync(TimeSpan.FromSeconds(10)));
        await reporter.DisconnectAsync();
        Assert.Equal(6, reporter.Stats.Sent);
    }

    [Fact]
    public async Task ARefusedKeyPausesSendingAndSaysSoOnce()
    {
        var fake = new FakeMoculi { Respond = _ => FakeMoculi.Status(HttpStatusCode.Unauthorized, "{\"message\":\"unknown key\"}") };
        var messages = new List<string>();
        var reporter = await TestOptions.ConnectedReporter(fake, o => o.Diagnostics = m => { lock (messages) messages.Add(m); });
        reporter.Info("held");
        await TestOptions.Eventually(() => fake.LogRequests.Count == 1);
        await Task.Delay(200);
        await reporter.DisconnectAsync(TimeSpan.FromMilliseconds(200));

        Assert.Single(fake.LogRequests); // paused, not hammering
        Assert.Single(messages, m => m.Contains("API key"));
    }

    [Fact]
    public async Task FailFastThrowsTheTypedError()
    {
        var fake = new FakeMoculi { Respond = _ => FakeMoculi.Status(HttpStatusCode.Unauthorized) };
        var reporter = new MoculiClient(TestOptions.For(fake, o => o.FailFast = true)).Reporter();
        await Assert.ThrowsAsync<MoculiAuthException>(() => reporter.ConnectAsync());
        await reporter.DisconnectAsync(TimeSpan.FromMilliseconds(100));

        var unreachable = new FakeMoculi { Respond = _ => throw new HttpRequestException("connection refused") };
        var second = new MoculiClient(TestOptions.For(unreachable, o => o.FailFast = true)).Reporter();
        await Assert.ThrowsAsync<MoculiUnavailableException>(() => second.ConnectAsync());
        await second.DisconnectAsync(TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public async Task WithoutFailFastAnUnreachableMoculiNeverStopsTheService()
    {
        var fake = new FakeMoculi { Respond = _ => throw new HttpRequestException("connection refused") };
        var reporter = new MoculiClient(TestOptions.For(fake)).Reporter();
        await reporter.ConnectAsync(); // no exception
        reporter.Info("still fine");
        await reporter.DisconnectAsync(TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public async Task AFullQueueDropsTheOldest()
    {
        var fake = new FakeMoculi();
        var reporter = new MoculiClient(TestOptions.For(fake, o => o.QueueCapacity = 2)).Reporter();
        for (int i = 0; i < 5; i++) reporter.Info("log " + i); // not connected yet: nothing drains
        Assert.Equal(3, reporter.Stats.Dropped);
        Assert.Equal(2, reporter.Stats.Pending);

        await reporter.ConnectAsync();
        Assert.True(await reporter.FlushAsync());
        await reporter.DisconnectAsync();
        Assert.Equal(new[] { "log 3", "log 4" }, fake.AllLogs.Select(l => l.GetProperty("rawMessage").GetString()));
    }

    [Fact]
    public async Task DisconnectSendsWhatIsLeftAndThenIgnoresLogs()
    {
        var fake = new FakeMoculi();
        var reporter = await TestOptions.ConnectedReporter(fake, o => o.Linger = TimeSpan.FromSeconds(30));
        reporter.Info("last words");
        await reporter.DisconnectAsync();
        reporter.Info("too late");

        Assert.Equal("last words", Assert.Single(fake.AllLogs).GetProperty("rawMessage").GetString());
    }

    [Fact]
    public async Task LogsCarryTheTraceTheyWereWrittenIn()
    {
        var fake = new FakeMoculi();
        var reporter = await TestOptions.ConnectedReporter(fake, o => o.Linger = TimeSpan.FromMilliseconds(200));
        using (MoculiTrace.Begin("3f2a9c1d00000000"))
        {
            await Task.Yield();
            reporter.Info("inside");
        }
        reporter.Info("outside");

        using (var activity = new Activity("otel").SetIdFormat(ActivityIdFormat.W3C).Start())
        {
            reporter.Info("from otel");
        }
        await reporter.FlushAsync();
        await reporter.DisconnectAsync();

        var logs = fake.AllLogs.ToDictionary(l => l.GetProperty("rawMessage").GetString()!);
        Assert.Equal("3f2a9c1d00000000", logs["inside"].GetProperty("traceId").GetString());
        Assert.Equal(16, logs["inside"].GetProperty("spanId").GetString()!.Length);
        Assert.False(logs["outside"].TryGetProperty("traceId", out _));
        Assert.Equal(32, logs["from otel"].GetProperty("traceId").GetString()!.Length);
    }

    [Fact]
    public async Task AttributesAndMessagesAreKeptInsideMoculisLimits()
    {
        var fake = new FakeMoculi();
        var reporter = await TestOptions.ConnectedReporter(fake);
        var many = Enumerable.Range(0, 60).Select(i => new KeyValuePair<string, object?>("k" + i, i)).ToList();
        many.Add(new("", "empty key"));
        many.Insert(0, new("long", new string('é', 2000)));
        reporter.Log(MoculiLevel.Info, new string('x', 40_000), many);
        await reporter.FlushAsync();
        await reporter.DisconnectAsync();

        var log = Assert.Single(fake.AllLogs);
        var attributes = log.GetProperty("attributes").EnumerateObject().ToList();
        Assert.Equal(50, attributes.Count);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(attributes[0].Value.GetString()!) <= 1024);
        Assert.Contains("truncated by Moculi", log.GetProperty("rawMessage").GetString());
    }

    [Fact]
    public void TheTraceHeaderIsCheckedBeforeItIsTrusted()
    {
        Assert.Null(MoculiTrace.Normalize(""));
        Assert.Null(MoculiTrace.Normalize("has space"));
        Assert.Null(MoculiTrace.Normalize(new string('a', 129)));
        Assert.Equal("abc", MoculiTrace.Normalize(" abc "));
        Assert.Equal(32, MoculiTrace.NewTraceId().Length);
    }

    [Fact]
    public async Task OutgoingCallsCarryTheTraceId()
    {
        var downstream = new FakeMoculi();
        using var http = new HttpClient(new MoculiTraceHandler(downstream));
        using (MoculiTrace.Begin("trace-1"))
        {
            await http.GetAsync("https://ledger.test/entries");
        }
        await http.GetAsync("https://ledger.test/outside");

        Assert.Equal("trace-1", downstream.Requests[0].Headers["X-Trace-Id"]);
        Assert.False(downstream.Requests[1].Headers.ContainsKey("X-Trace-Id"));
    }
}
