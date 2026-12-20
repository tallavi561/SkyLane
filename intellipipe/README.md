# IntelliPipe (System B)

Low/medium-volume synchronous heavy pipeline simulating an algorithm engine and external AI provider in **.NET 8**.

## Services & Ports

| Service | `serviceName` | Port | Role |
|---|---|---|---|
| `IntelliPipe.ApiGateway` | `intellipipe-api-gateway` | `4200` | Enforces hard gateway timeout (`GATEWAY_TIMEOUT_MS`, default `2500ms`) & header propagation |
| `IntelliPipe.Orchestrator` | `intellipipe-orchestrator` | `4201` | Sync orchestration, retry + backoff/jitter, circuit breaker toggle, Fault Controller, `/ui` |
| `IntelliPipe.AlgoEngine` | `intellipipe-algo-engine` | `4202` | Synthetic CPU/Memory compute, bounded memory leak & CPU throttling simulation |
| `IntelliPipe.AiGatewayMock` | `intellipipe-ai-mock` | `4203` | External AI provider mock (latency, `429`, `503`, `p99`, schema drift, confidence drop) |
| `IntelliPipe.LoadGen` | `intellipipe-load-gen` | *(worker)* | Sends continuous mixed `small`/`large` requests with `tenantId` and `idempotencyKey` |

## Fault Catalog

| `faultType` | Effect |
|---|---|
| `timeout_cascade` | Delays `AI Mock` to `3.4s` (> `2.5s` gateway timeout) → `504` cascade |
| `rate_limit_429` | Returns `429` targeted to selected `tenantId` |
| `retry_storm` | Transient `503`s + disables retry jitter → high Amplification Factor |
| `tail_latency_p99` | Heavy delay on ~25% of `large` requests → `p50` normal, `p99` spikes |
| `memory_cpu_spike` | Retains chunks up to 256MB cap + 12x SHA256 iterations (safe local simulation) |
| `schema_drift` | Returns `200 OK` with renamed key `pred_v2` → Orchestrator logs `SCHEMA_DRIFT_PARSE_ERROR` |
| `quality_regression` | Returns `200 OK` valid JSON with `confidence < 0.40` (silent degradation) |

## Monitoring & Ground Truth

- Unified JSON logs to `stdout` (`ts`, `eventTs`, `level`, `system`, `service`, `traceId`, `spanId`, `parentSpanId`, `requestId`, `tenantId`, `region`, `msg`).
- Local **Moculi .NET SDK** wired in (`MOCULI_URL`, `MOCULI_API_KEY`).
- Ground Truth records written to `ground-truth/intellipipe.jsonl`.
