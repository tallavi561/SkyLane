using System.Collections.Concurrent;

namespace Synthetic.Common;

public sealed record FaultActivationRequest(
    string FaultType,
    string? TargetService = null,
    int? TtlSeconds = 60,
    string? TenantId = null,
    string? Region = null,
    string? DeviceId = null,
    double? Percent = 100,
    Dictionary<string, object?>? Params = null);

public sealed record ActiveFault(
    string IncidentId,
    string System,
    string FaultType,
    string TargetService,
    DateTimeOffset StartTs,
    DateTimeOffset? EndTs,
    string? TenantId,
    string? Region,
    string? DeviceId,
    double Percent,
    Dictionary<string, object?> Params)
{
    public bool IsExpired(DateTimeOffset now) => EndTs.HasValue && now >= EndTs.Value;

    public bool Matches(string? tenantId = null, string? region = null, string? deviceId = null)
    {
        if (IsExpired(DateTimeOffset.UtcNow)) return false;
        if (!string.IsNullOrWhiteSpace(TenantId) && !string.Equals(TenantId, "all", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(Region) && !string.Equals(Region, "all", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Region, region, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(DeviceId) && !string.Equals(DeviceId, "all", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (Percent <= 0) return false;
        if (Percent < 100 && Random.Shared.NextDouble() * 100.0 > Percent) return false;
        return true;
    }
}

public sealed record GroundTruthRecord(
    string IncidentId,
    string System,
    string FaultType,
    string Action, // "START" | "END"
    DateTimeOffset StartTs,
    DateTimeOffset? EndTs,
    string TargetService,
    string? TenantId,
    string? Region,
    string? DeviceId,
    double Percent,
    Dictionary<string, object?> Params);

/// <summary>
/// Thread-safe registry of currently active faults for a system, backed by a GroundTruthWriter.
/// </summary>
public sealed class FaultRegistry(string system, GroundTruthWriter? groundTruth = null)
{
    private readonly ConcurrentDictionary<string, ActiveFault> _active = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ActiveFault> GetActive()
    {
        PruneExpired();
        return _active.Values.OrderBy(f => f.StartTs).ToList();
    }

    public ActiveFault Activate(FaultActivationRequest req)
    {
        PruneExpired();
        var now = DateTimeOffset.UtcNow;
        var ttl = req.TtlSeconds is > 0 ? req.TtlSeconds.Value : 60;
        var incidentId = $"inc_{system}_{req.FaultType}_{Guid.NewGuid().ToString("N")[..8]}";
        var fault = new ActiveFault(
            IncidentId: incidentId,
            System: system,
            FaultType: req.FaultType.Trim().ToLowerInvariant(),
            TargetService: string.IsNullOrWhiteSpace(req.TargetService) ? system : req.TargetService.Trim(),
            StartTs: now,
            EndTs: now.AddSeconds(ttl),
            TenantId: string.IsNullOrWhiteSpace(req.TenantId) ? null : req.TenantId.Trim(),
            Region: string.IsNullOrWhiteSpace(req.Region) ? null : req.Region.Trim(),
            DeviceId: string.IsNullOrWhiteSpace(req.DeviceId) ? null : req.DeviceId.Trim(),
            Percent: req.Percent is >= 0 and <= 100 ? req.Percent.Value : 100,
            Params: req.Params is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(req.Params));

        _active[fault.FaultType] = fault;

        groundTruth?.Record(new GroundTruthRecord(
            fault.IncidentId, fault.System, fault.FaultType, "START",
            fault.StartTs, fault.EndTs, fault.TargetService,
            fault.TenantId, fault.Region, fault.DeviceId, fault.Percent, fault.Params));

        return fault;
    }

    public bool Deactivate(string faultType)
    {
        if (!_active.TryRemove(faultType.Trim().ToLowerInvariant(), out var removed))
            return false;

        groundTruth?.Record(new GroundTruthRecord(
            removed.IncidentId, removed.System, removed.FaultType, "END",
            removed.StartTs, DateTimeOffset.UtcNow, removed.TargetService,
            removed.TenantId, removed.Region, removed.DeviceId, removed.Percent, removed.Params));

        return true;
    }

    public int ClearAll()
    {
        var count = 0;
        foreach (var key in _active.Keys.ToList())
        {
            if (Deactivate(key)) count++;
        }
        return count;
    }

    public ActiveFault? Get(string faultType)
    {
        PruneExpired();
        return _active.TryGetValue(faultType.Trim().ToLowerInvariant(), out var fault) ? fault : null;
    }

    public bool IsActive(string faultType, string? tenantId = null, string? region = null, string? deviceId = null)
    {
        var fault = Get(faultType);
        return fault is not null && fault.Matches(tenantId, region, deviceId);
    }

    public void ReplaceFromSnapshot(IEnumerable<ActiveFault> snapshot)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in snapshot)
        {
            if (!f.IsExpired(DateTimeOffset.UtcNow))
            {
                _active[f.FaultType] = f;
                keep.Add(f.FaultType);
            }
        }
        foreach (var key in _active.Keys.ToList())
        {
            if (!keep.Contains(key))
                _active.TryRemove(key, out _);
        }
    }

    private void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, fault) in _active.ToList())
        {
            if (fault.IsExpired(now) && _active.TryRemove(key, out var expired))
            {
                groundTruth?.Record(new GroundTruthRecord(
                    expired.IncidentId, expired.System, expired.FaultType, "END",
                    expired.StartTs, now, expired.TargetService,
                    expired.TenantId, expired.Region, expired.DeviceId, expired.Percent, expired.Params));
            }
        }
    }
}
