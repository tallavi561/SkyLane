namespace FleetStream.Contracts;

public sealed record TelemetryEvent(
    string DeviceId,
    string TenantId,
    string Region,
    double Lat,
    double Lng,
    double SpeedKmh,
    double AltitudeM,
    long SeqNum,
    DateTimeOffset EventTs,
    DateTimeOffset? IngestTs = null,
    string? TraceId = null,
    string? SpanId = null,
    string? RequestId = null,
    bool IsPoison = false,
    string? FaultTag = null);

public sealed record BrokerMessage(
    long Offset,
    string Topic,
    string Key,
    string PayloadJson,
    DateTimeOffset PublishedAt,
    string? TraceId = null,
    string? ParentSpanId = null,
    string? RequestId = null,
    string? TenantId = null,
    string? Region = null);

public sealed record PublishRequest(
    string Topic,
    string Key,
    string PayloadJson,
    string? TraceId = null,
    string? ParentSpanId = null,
    string? RequestId = null,
    string? TenantId = null,
    string? Region = null);

public sealed record CommitRequest(string Group, long Offset);

public sealed record TopicStats(
    string Topic,
    long TotalMessages,
    long LatestOffset,
    Dictionary<string, long> GroupOffsets,
    Dictionary<string, long> GroupLags);

public sealed record GeoFenceAlert(
    string AlertId,
    string DeviceId,
    string TenantId,
    string Region,
    string ZoneName,
    double Lat,
    double Lng,
    DateTimeOffset EventTs,
    DateTimeOffset DetectedTs,
    string Reason,
    string? TraceId);

public sealed record DeviceState(
    string DeviceId,
    string TenantId,
    string Region,
    double Lat,
    double Lng,
    double SpeedKmh,
    double AltitudeM,
    long SeqNum,
    DateTimeOffset EventTs,
    DateTimeOffset DbUpdatedTs,
    DateTimeOffset CacheUpdatedTs,
    bool InGeoFence,
    bool IsStale,
    bool IsFaulted,
    string? StatusLabel);

public static class FleetStreamTopics
{
    public const string GpsEvents = "gps-events";
    public const string GpsEventsDlq = "gps-events-dlq";
}
