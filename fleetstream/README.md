# FleetStream (System A)

High-RPS streaming, queue, consumer lag, and distributed state synthetic harness built in **.NET 8**.

## Services & Ports

| Service | `serviceName` | Port | Role |
|---|---|---|---|
| `FleetStream.IngestApi` | `fleetstream-ingest-api` | `4100` | Ingest API (`/telemetry`, `/telemetry/batch`), Fault Controller, Ground Truth writer, `/ui` live Canvas dashboard |
| `FleetStream.GeoFenceWorker` | `fleetstream-geofence-worker` | `4101` | Consumes `gps-events`, checks `TLV-Restricted-Zone-A` polygon, routes poison pills to `gps-events-dlq` |
| `FleetStream.StateWorker` | `fleetstream-state-worker` | `4102` | Consumes `gps-events`, maintains Cache + DB state & history, exposes `GET /devices/{id}` |
| `FleetStream.Broker` | `fleetstream-broker` | `4103` | Lightweight local topic broker (consumer groups, offset commit, lag, DLQ) — no Docker required |
| `FleetStream.TelemetryGen` | `fleetstream-telemetry-gen` | *(worker)* | Emits continuous GPS batches and x3 bursts during `lag_spike` |

## Fault Catalog

| `faultType` | Effect |
|---|---|
| `lag_spike` | Slows `GeoFenceWorker` + triggers generator burst → growing `offset lag` and `eventTs` lag |
| `poison_pill` | Injects out-of-range coordinates → ERROR log + simulated restart + message routed to `gps-events-dlq` |
| `clock_skew` | Backdates `eventTs` by 2–10 minutes → false/stale Geo-Fence alerts & visible `ts` vs `eventTs` gap |
| `duplicate_storm` | `StateWorker` skips offset commit → duplicate `seqNum` writes and elevated write churn |
| `cache_drift` | Disables cache invalidation → `GET /devices/{id}` returns `200 OK` with stale state |
| `db_lock` | Delays DB writes + intermittent `DB_TX_TIMEOUT` errors → upstream backpressure |

## Monitoring & Ground Truth

- Every service emits unified JSON logs to `stdout` (`ts`, `eventTs`, `level`, `system`, `service`, `traceId`, `spanId`, `parentSpanId`, `requestId`, `tenantId`, `region`, `msg`).
- Every service wires in the local **Moculi .NET SDK** (`MOCULI_URL`, `MOCULI_API_KEY`). Without `MOCULI_API_KEY`, reporting stays cleanly disabled.
- Fault activations/deactivations are written separately to `ground-truth/fleetstream.jsonl`.
