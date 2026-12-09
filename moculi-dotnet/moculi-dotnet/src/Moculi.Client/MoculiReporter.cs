using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Moculi.Internal;

namespace Moculi;

/// <summary>Counters of what a reporter did, for health pages and tests.</summary>
public readonly record struct MoculiReporterStats(long Queued, long Sent, long Dropped, long Refused, long Failed, int Pending);

/// <summary>
/// Sends this service's logs and heartbeats to Moculi (kafkajs: the producer).
/// <list type="bullet">
/// <item><see cref="ConnectAsync"/> sends the first heartbeat and starts the background work.</item>
/// <item><see cref="Log"/> and its shortcuts return at once: the log goes on an in-memory queue,
/// and every <see cref="MoculiOptions.Linger"/> what was gathered goes out in one gzip request.</item>
/// <item><see cref="DisconnectAsync"/> sends what is left and stops.</item>
/// </list>
/// Logging never throws and never blocks. When Moculi is unreachable, batches are retried with
/// backoff; when the queue is full the oldest logs are dropped (and counted in <see cref="Stats"/>).
/// </summary>
public sealed class MoculiReporter : IAsyncDisposable
{
    /// <summary>
    /// The logging category the SDK would use for itself. Logging bridges (ILogger, Serilog) never
    /// send it to Moculi, so the SDK's own messages can't loop back into it.
    /// </summary>
    public const string SdkCategory = "Moculi.Sdk";

    private static readonly TimeSpan AuthPause = TimeSpan.FromMinutes(10);
    private const int MaxBatchBytes = 4 * 1024 * 1024; // uncompressed; the server takes 16 MB, the gateway 2 MB compressed

    private readonly MoculiOptions _options;
    private readonly MoculiTransport? _transport;
    private readonly Channel<MoculiLog>? _queue;
    private readonly ProcessSampler _sampler = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, bool> _warned = new();
    private readonly object _lifecycle = new();

    private Task? _sender;
    private Task? _heartbeats;
    private SemaphoreSlim? _inFlight;
    private volatile int _state; // 0 new, 1 connected, 2 disconnected
    private volatile int _status = (int)MoculiStatus.Up;
    private long _pausedUntilTicks;
    private volatile bool _flushing;

    private long _queued, _sent, _dropped, _refused, _failed;
    private int _pending;

    internal MoculiReporter(MoculiOptions resolvedOptions)
    {
        _options = resolvedOptions;
        if (_options.ApiKey == null) return; // off: every call below does nothing

        _transport = new MoculiTransport(_options);
        _queue = Channel.CreateBounded<MoculiLog>(
            new BoundedChannelOptions(_options.QueueCapacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            _ =>
            {
                Interlocked.Increment(ref _dropped);
                Interlocked.Decrement(ref _pending);
                Diagnose("dropped", "the Moculi queue is full, so the oldest logs are being dropped (is Moculi reachable?)");
            });
    }

    /// <summary>False when no API key was given (MOCULI_API_KEY unset): nothing is sent.</summary>
    public bool Enabled => _transport != null;

    /// <summary>What was queued, sent, dropped (queue full), refused (invalid) and failed (gave up after retries).</summary>
    public MoculiReporterStats Stats => new(
        Interlocked.Read(ref _queued), Interlocked.Read(ref _sent), Interlocked.Read(ref _dropped),
        Interlocked.Read(ref _refused), Interlocked.Read(ref _failed), Volatile.Read(ref _pending));

    /// <summary>The status the next heartbeat sends. Down opens an incident: only when the service really can't work.</summary>
    public MoculiStatus Status
    {
        get => (MoculiStatus)_status;
        set => _status = (int)value;
    }

    /// <summary>
    /// Sends the first heartbeat (so the service appears on the Architecture page) and starts
    /// sending logs and heartbeats in the background. Problems are reported to
    /// <see cref="MoculiOptions.Diagnostics"/>; with <see cref="MoculiOptions.FailFast"/> they are thrown
    /// (<see cref="MoculiAuthException"/>, <see cref="MoculiUnavailableException"/>, ...).
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (!Enabled)
        {
            Diagnose("off", "MOCULI_API_KEY is not set, so Moculi reporting is off");
            return;
        }
        lock (_lifecycle)
        {
            if (_state == 2) throw new ObjectDisposedException(nameof(MoculiReporter));
            if (_state == 1) return;
            _state = 1;
            _inFlight = new SemaphoreSlim(_options.MaxInFlight);
            // Background loops must not inherit the caller's trace or Activity.
            using (ExecutionContext.SuppressFlow())
            {
                _sender = Task.Run(() => SendLoopAsync(_stop.Token));
            }
        }

        if (_options.HeartbeatInterval > TimeSpan.Zero)
        {
            try
            {
                await SendHeartbeatAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (MoculiException e)
            {
                Note(e);
                if (_options.FailFast) throw;
            }
            using (ExecutionContext.SuppressFlow())
            {
                _heartbeats = Task.Run(() => HeartbeatLoopAsync(_stop.Token));
            }
        }
    }

    /// <summary>Queues a log. Returns at once; never throws.</summary>
    /// <param name="level">The level; Error and Fatal count for incidents.</param>
    /// <param name="message">The message. No secrets or personal data: the team and the project's AI read it.</param>
    /// <param name="attributes">Optional context (http.route, user.id, ...), flat key and value.</param>
    /// <param name="exception">Optional exception, appended to the message.</param>
    /// <param name="ip">Optional client IP (personal data: only where the team needs it).</param>
    public void Log(MoculiLevel level, string message, IEnumerable<KeyValuePair<string, object?>>? attributes = null,
        Exception? exception = null, string? ip = null)
    {
        if (_queue == null || _state == 2) return;
        try
        {
            var (traceId, spanId) = MoculiTrace.Current(_options.UseActivityTraceIds);
            string text = exception == null ? message : (string.IsNullOrEmpty(message) ? exception.ToString() : message + "\n" + exception);
            var log = new MoculiLog(level, text, DateTimeOffset.UtcNow, traceId, spanId, ip, attributes);
            Interlocked.Increment(ref _pending);
            Interlocked.Increment(ref _queued);
            _queue.Writer.TryWrite(log); // bounded, drop-oldest: always succeeds while open
        }
        catch (Exception e)
        {
            Diagnose("log-failed", "a log could not be queued: " + e.Message);
        }
    }

    /// <summary>Queues a TRACE log.</summary>
    public void Trace(string message, object? attributes = null) => Log(MoculiLevel.Trace, message, Attributes(attributes));
    /// <summary>Queues a DEBUG log.</summary>
    public void Debug(string message, object? attributes = null) => Log(MoculiLevel.Debug, message, Attributes(attributes));
    /// <summary>Queues an INFO log.</summary>
    public void Info(string message, object? attributes = null) => Log(MoculiLevel.Info, message, Attributes(attributes));
    /// <summary>Queues a WARN log (also for a caller's mistake, a 4xx).</summary>
    public void Warn(string message, object? attributes = null) => Log(MoculiLevel.Warn, message, Attributes(attributes));
    /// <summary>Queues an ERROR log: a real failure of this service.</summary>
    public void Error(string message, Exception? exception = null, object? attributes = null) => Log(MoculiLevel.Error, message, Attributes(attributes), exception);
    /// <summary>Queues a FATAL log: the service can't go on. Opens an incident at once.</summary>
    public void Fatal(string message, Exception? exception = null, object? attributes = null) => Log(MoculiLevel.Fatal, message, Attributes(attributes), exception);

    /// <summary>
    /// Sends everything queued so far, without waiting for the linger. True when all of it was
    /// handled (sent, or refused by Moculi) before the timeout (default 5 s).
    /// </summary>
    public async Task<bool> FlushAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (!Enabled || _sender == null) return Volatile.Read(ref _pending) == 0;
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        _flushing = true;
        try
        {
            while (Volatile.Read(ref _pending) > 0)
            {
                if (DateTime.UtcNow >= deadline || _sender.IsCompleted) return false;
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            }
            return true;
        }
        finally
        {
            _flushing = false;
        }
    }

    /// <summary>Sends one heartbeat now and waits for Moculi's answer. Throws the typed <see cref="MoculiException"/>s.</summary>
    public async Task SendHeartbeatAsync(CancellationToken cancellationToken = default)
    {
        if (_transport == null) return;
        var (cpu, memory) = _sampler.Sample();
        var status = Status;
        await _transport.SendHeartbeatAsync(w => WriteHeartbeat(w, status, cpu, memory), cancellationToken).ConfigureAwait(false);
        Clear("heartbeat");
        Clear("auth");
    }

    /// <summary>Sends what is left (up to <paramref name="timeout"/>, default 5 s) and stops. Logging afterwards does nothing.</summary>
    public async Task DisconnectAsync(TimeSpan? timeout = null)
    {
        lock (_lifecycle)
        {
            if (_state == 2) return;
            bool wasConnected = _state == 1;
            _state = 2;
            if (!wasConnected)
            {
                _queue?.Writer.TryComplete();
                _transport?.Dispose();
                return;
            }
        }
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        _queue!.Writer.TryComplete();
        _flushing = true;
        var sender = _sender ?? Task.CompletedTask;
        var left = deadline - DateTime.UtcNow;
        if (left > TimeSpan.Zero)
            await Task.WhenAny(sender, Task.Delay(left)).ConfigureAwait(false);
        while (Volatile.Read(ref _pending) > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10).ConfigureAwait(false);
        if (Volatile.Read(ref _pending) > 0)
            Diagnose("shutdown", Volatile.Read(ref _pending) + " logs were not sent to Moculi before shutdown");
        _stop.Cancel();
        try
        {
            await Task.WhenAll(sender, _heartbeats ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Stopping: whatever was still running was cancelled.
        }
        _transport!.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await DisconnectAsync().ConfigureAwait(false);

    private async Task SendLoopAsync(CancellationToken stop)
    {
        var reader = _queue!.Reader;
        var running = new List<Task>();
        try
        {
            while (await reader.WaitToReadAsync(stop).ConfigureAwait(false))
            {
                var batch = await GatherAsync(reader, stop).ConfigureAwait(false);
                if (batch.Count == 0) continue;
                await WaitWhilePausedAsync(stop).ConfigureAwait(false);
                await _inFlight!.WaitAsync(stop).ConfigureAwait(false);
                running.RemoveAll(t => t.IsCompleted);
                running.Add(SendBatchAsync(batch, stop));
            }
            await Task.WhenAll(running).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    /// <summary>Takes what is queued, waiting up to the linger for more, up to the batch size.</summary>
    private async Task<List<MoculiLog>> GatherAsync(ChannelReader<MoculiLog> reader, CancellationToken stop)
    {
        var batch = new List<MoculiLog>(Math.Min(_options.MaxBatchSize, 64));
        int bytes = 0;
        var lingerEnds = DateTime.UtcNow + _options.Linger;
        while (batch.Count < _options.MaxBatchSize && bytes < MaxBatchBytes)
        {
            if (reader.TryRead(out var log))
            {
                batch.Add(log);
                bytes += log.EstimatedBytes();
                continue;
            }
            var left = lingerEnds - DateTime.UtcNow;
            if (left <= TimeSpan.Zero || _flushing || reader.Completion.IsCompleted) break;
            var more = reader.WaitToReadAsync(stop).AsTask();
            if (await Task.WhenAny(more, Task.Delay(left, stop)).ConfigureAwait(false) != more || !await more.ConfigureAwait(false))
                break;
        }
        return batch;
    }

    private async Task SendBatchAsync(List<MoculiLog> batch, CancellationToken stop)
    {
        try
        {
            await DeliverAsync(batch, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Done(batch.Count);
        }
        catch (Exception e)
        {
            Interlocked.Add(ref _failed, batch.Count);
            Done(batch.Count);
            Diagnose("unexpected", "a batch of logs was lost: " + e.Message);
        }
        finally
        {
            _inFlight!.Release();
        }
    }

    /// <summary>Sends a batch until it is accepted, refused, or out of retries.</summary>
    private async Task DeliverAsync(IReadOnlyList<MoculiLog> batch, CancellationToken stop)
    {
        int failures = 0;
        while (batch.Count > 0)
        {
            await WaitWhilePausedAsync(stop).ConfigureAwait(false);
            try
            {
                var outcome = await _transport!.SendLogsAsync(batch, stop).ConfigureAwait(false);
                Interlocked.Add(ref _sent, outcome.Accepted);
                if (outcome.Refused > 0)
                {
                    Interlocked.Add(ref _refused, outcome.Refused);
                    Diagnose("refused", "Moculi refused " + outcome.Refused + " log(s): " + (outcome.FirstRefusal ?? "invalid"));
                }
                Done(batch.Count - outcome.Retry.Count);
                Clear("unavailable");
                Clear("gave-up");
                Clear("auth");
                batch = outcome.Retry;
                if (batch.Count > 0) PauseFor(TimeSpan.FromSeconds(1)); // its queue was full: a moment, then the rest
                failures = 0;
            }
            catch (MoculiAuthException e)
            {
                Note(e);
                PauseFor(AuthPause); // keep the logs; the key may be fixed meanwhile
            }
            catch (MoculiRateLimitedException e)
            {
                PauseFor(e.RetryAfter);
            }
            catch (MoculiValidationException e) when (e.StatusCode == System.Net.HttpStatusCode.RequestEntityTooLarge && batch.Count > 1)
            {
                int half = batch.Count / 2;
                await DeliverAsync(batch.Take(half).ToList(), stop).ConfigureAwait(false);
                await DeliverAsync(batch.Skip(half).ToList(), stop).ConfigureAwait(false);
                return;
            }
            catch (MoculiValidationException e)
            {
                Interlocked.Add(ref _refused, batch.Count);
                Done(batch.Count);
                Diagnose("refused", "Moculi refused " + batch.Count + " log(s): " + e.Message);
                return;
            }
            catch (MoculiUnavailableException e)
            {
                if (++failures > _options.MaxRetries)
                {
                    Interlocked.Add(ref _failed, batch.Count);
                    Done(batch.Count);
                    Diagnose("gave-up", "gave up on " + batch.Count + " log(s) after " + _options.MaxRetries + " retries: " + e.Message);
                    return;
                }
                Diagnose("unavailable", e.Message + " (retrying)");
                await Task.Delay(Backoff(failures), stop).ConfigureAwait(false);
            }
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(_options.HeartbeatInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                try
                {
                    await SendHeartbeatAsync(stop).ConfigureAwait(false);
                }
                catch (MoculiException e)
                {
                    Note(e);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void WriteHeartbeat(Utf8JsonWriter w, MoculiStatus status, double? cpu, double? memory)
    {
        w.WriteStartObject();
        w.WriteString("serviceName", _options.ServiceName);
        w.WriteString("status", status.ToString().ToUpperInvariant());
        if (!string.IsNullOrWhiteSpace(_options.Description)) w.WriteString("description", _options.Description);
        if (!string.IsNullOrWhiteSpace(_options.ProcessName)) w.WriteString("processName", _options.ProcessName);
        if (_options.Calls.Count > 0)
        {
            w.WriteStartArray("calls");
            foreach (var c in _options.Calls) w.WriteStringValue(c);
            w.WriteEndArray();
        }
        if (cpu is { } c1) w.WriteNumber("cpuPercent", c1);
        if (memory is { } m) w.WriteNumber("memoryMb", m);
        w.WriteEndObject();
    }

    private async Task WaitWhilePausedAsync(CancellationToken stop)
    {
        while (true)
        {
            var left = new DateTime(Interlocked.Read(ref _pausedUntilTicks), DateTimeKind.Utc) - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return;
            await Task.Delay(left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1), stop).ConfigureAwait(false);
        }
    }

    private void PauseFor(TimeSpan duration)
    {
        long until = (DateTime.UtcNow + duration).Ticks;
        long current;
        do
        {
            current = Interlocked.Read(ref _pausedUntilTicks);
            if (current >= until) return;
        } while (Interlocked.CompareExchange(ref _pausedUntilTicks, until, current) != current);
    }

    private static TimeSpan Backoff(int failures)
    {
        double seconds = Math.Min(30, 0.5 * Math.Pow(2, failures - 1));
        return TimeSpan.FromSeconds(seconds * (0.8 + Random.Shared.NextDouble() * 0.4));
    }

    private void Done(int count)
    {
        if (count > 0) Interlocked.Add(ref _pending, -count);
    }

    private void Note(MoculiException e)
    {
        if (e is MoculiAuthException)
            Diagnose("auth", "Moculi refused the API key; sending is paused (check MOCULI_API_KEY under Settings, Environments and keys)");
        else
            Diagnose("heartbeat", "heartbeat not delivered: " + e.Message);
    }

    /// <summary>Reports a problem once, until it clears, so a long outage doesn't flood the console.</summary>
    private void Diagnose(string kind, string message)
    {
        if (!_warned.TryAdd(kind, true)) return;
        try
        {
            _options.Diagnostics!(message);
        }
        catch (Exception)
        {
            // A broken diagnostics callback must not break logging.
        }
    }

    private void Clear(string kind) => _warned.TryRemove(kind, out _);

    private static IEnumerable<KeyValuePair<string, object?>>? Attributes(object? attributes) => attributes switch
    {
        null => null,
        IEnumerable<KeyValuePair<string, object?>> pairs => pairs,
        IEnumerable<KeyValuePair<string, string>> strings => strings.Select(p => new KeyValuePair<string, object?>(p.Key, p.Value)),
        _ => attributes.GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0)
            .Select(p => new KeyValuePair<string, object?>(p.Name, p.GetValue(attributes))),
    };
}
