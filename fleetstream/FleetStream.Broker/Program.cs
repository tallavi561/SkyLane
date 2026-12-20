using System.Collections.Concurrent;
using FleetStream.Contracts;
using Synthetic.Common;

var builder = ServiceBootstrap.CreateBuilder(
    args,
    system: "fleetstream",
    serviceName: "fleetstream-broker",
    description: "Lightweight local Kafka/Redpanda-compatible topic broker with consumer groups, offsets, lag and DLQ",
    defaultPort: 4103);

builder.Services.AddSingleton<TopicBrokerStore>();

var app = builder.Build();
app.ConfigureApp("fleetstream", "fleetstream-broker");

app.MapPost("/topics/{topic}/publish", (string topic, PublishRequest req, TopicBrokerStore store) =>
{
    var msg = store.Publish(topic, req);
    return Results.Accepted(value: new { msg.Offset, msg.Topic, msg.PublishedAt });
});

app.MapPost("/topics/{topic}/publish-batch", (string topic, List<PublishRequest> items, TopicBrokerStore store) =>
{
    if (items.Count == 0) return Results.BadRequest(new { error = "empty batch" });
    var offsets = new List<long>(items.Count);
    foreach (var item in items)
        offsets.Add(store.Publish(topic, item).Offset);
    return Results.Accepted(value: new { topic, count = offsets.Count, lastOffset = offsets[^1] });
});

app.MapGet("/topics/{topic}/consume", (string topic, string group, int? max, TopicBrokerStore store) =>
{
    var batchSize = Math.Clamp(max ?? 50, 1, 500);
    var result = store.Consume(topic, group, batchSize);
    return Results.Ok(result);
});

app.MapPost("/topics/{topic}/commit", (string topic, CommitRequest req, TopicBrokerStore store) =>
{
    store.Commit(topic, req.Group, req.Offset);
    return Results.Ok(new { topic, req.Group, committedOffset = req.Offset });
});

app.MapGet("/topics/stats", (TopicBrokerStore store) => Results.Ok(store.GetStats()));

app.MapGet("/topics/{topic}/dlq", (string topic, int? take, TopicBrokerStore store) =>
    Results.Ok(store.GetRecentMessages(topic, Math.Clamp(take ?? 50, 1, 200))));

app.MapPost("/topics/reset", (TopicBrokerStore store) =>
{
    store.Reset();
    return Results.Ok(new { status = "reset" });
});

app.Run();

sealed class TopicBrokerStore
{
    private const int MaxRetainedPerTopic = 5000;
    private readonly ConcurrentDictionary<string, TopicLog> _topics = new(StringComparer.OrdinalIgnoreCase);

    public TopicBrokerStore()
    {
        _topics.TryAdd(FleetStreamTopics.GpsEvents, new TopicLog(FleetStreamTopics.GpsEvents));
        _topics.TryAdd(FleetStreamTopics.GpsEventsDlq, new TopicLog(FleetStreamTopics.GpsEventsDlq));
    }

    public BrokerMessage Publish(string topic, PublishRequest req)
    {
        var log = _topics.GetOrAdd(topic, t => new TopicLog(t));
        return log.Append(req);
    }

    public List<BrokerMessage> Consume(string topic, string group, int max)
    {
        var log = _topics.GetOrAdd(topic, t => new TopicLog(t));
        return log.ReadForGroup(group, max);
    }

    public void Commit(string topic, string group, long offset)
    {
        var log = _topics.GetOrAdd(topic, t => new TopicLog(t));
        log.Commit(group, offset);
    }

    public List<TopicStats> GetStats() => _topics.Values.Select(t => t.Stats()).OrderBy(s => s.Topic).ToList();

    public List<BrokerMessage> GetRecentMessages(string topic, int take)
    {
        return _topics.TryGetValue(topic, out var log) ? log.GetRecent(take) : new List<BrokerMessage>();
    }

    public void Reset()
    {
        foreach (var t in _topics.Values) t.Reset();
    }

    private sealed class TopicLog(string name)
    {
        private readonly object _lock = new();
        private readonly List<BrokerMessage> _messages = new();
        private readonly Dictionary<string, long> _groupOffsets = new(StringComparer.OrdinalIgnoreCase);
        private long _nextOffset;
        private long _totalMessages;

        public BrokerMessage Append(PublishRequest req)
        {
            lock (_lock)
            {
                var offset = _nextOffset++;
                var msg = new BrokerMessage(
                    Offset: offset,
                    Topic: name,
                    Key: req.Key,
                    PayloadJson: req.PayloadJson,
                    PublishedAt: DateTimeOffset.UtcNow,
                    TraceId: req.TraceId,
                    ParentSpanId: req.ParentSpanId,
                    RequestId: req.RequestId,
                    TenantId: req.TenantId,
                    Region: req.Region);
                _messages.Add(msg);
                _totalMessages++;
                if (_messages.Count > MaxRetainedPerTopic)
                    _messages.RemoveRange(0, _messages.Count - MaxRetainedPerTopic);
                return msg;
            }
        }

        public List<BrokerMessage> ReadForGroup(string group, int max)
        {
            lock (_lock)
            {
                var committed = _groupOffsets.TryGetValue(group, out var c) ? c : -1;
                var startOffset = committed + 1;
                var minRetained = _messages.Count > 0 ? _messages[0].Offset : _nextOffset;
                if (startOffset < minRetained) startOffset = minRetained;

                var result = new List<BrokerMessage>(Math.Min(max, _messages.Count));
                foreach (var m in _messages)
                {
                    if (m.Offset >= startOffset)
                    {
                        result.Add(m);
                        if (result.Count >= max) break;
                    }
                }
                return result;
            }
        }

        public void Commit(string group, long offset)
        {
            lock (_lock)
            {
                if (!_groupOffsets.TryGetValue(group, out var cur) || offset > cur)
                    _groupOffsets[group] = offset;
            }
        }

        public TopicStats Stats()
        {
            lock (_lock)
            {
                var latest = _nextOffset - 1;
                var offsets = new Dictionary<string, long>(_groupOffsets);
                var lags = new Dictionary<string, long>();
                foreach (var (g, off) in _groupOffsets)
                    lags[g] = Math.Max(0, latest - off);
                return new TopicStats(name, _totalMessages, Math.Max(0, _nextOffset), offsets, lags);
            }
        }

        public List<BrokerMessage> GetRecent(int take)
        {
            lock (_lock)
            {
                return _messages.TakeLast(take).Reverse().ToList();
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                _messages.Clear();
                _groupOffsets.Clear();
                _nextOffset = 0;
                _totalMessages = 0;
            }
        }
    }
}
