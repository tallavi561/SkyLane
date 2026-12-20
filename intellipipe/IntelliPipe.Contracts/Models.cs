namespace IntelliPipe.Contracts;

public sealed record PipelineRequest(
    string TenantId,
    string Size, // "small" | "large"
    string IdempotencyKey,
    string? Region = "il-central-1",
    string? Payload = null);

public sealed record AlgoResult(
    string ScoreHash,
    double DurationMs,
    double MemoryMb,
    double CpuEstimatePct,
    string? FaultNote = null);

public sealed record PipelineExecutionRecord(
    DateTimeOffset Ts,
    string TraceId,
    string RequestId,
    string TenantId,
    string Size,
    int StatusCode,
    double LatencyMs,
    int Attempts,
    double? Confidence,
    bool SchemaDrift,
    bool QualityDegraded,
    double AlgoMemoryMb,
    string? Error);

public sealed record OrchestratorOptionsDto(
    bool CircuitBreakerEnabled,
    bool RetryJitterEnabled,
    int MaxRetries,
    int GatewayTimeoutMs);
