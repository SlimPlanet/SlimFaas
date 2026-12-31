# OpenTelemetry Integration

SlimFaas provides built-in support for OpenTelemetry, enabling comprehensive observability of your serverless functions through distributed tracing, metrics, and logs.

DLQ counts and durable transition totals are available separately at
`GET /data/dead-letters/-/metrics`, protected by DLQ visibility. They are not
exported through the general `/metrics` endpoint. See
[DLQ observability](async-functions.md#observability-and-upgrades) for scrape,
replication, and node-local persistence-failure counter semantics.

---

## 🚀 Features

* **Automatic instrumentation** of ASP.NET Core and HTTP client calls
* **OTLP export** to any compatible backend (Jaeger, Tempo, Prometheus, etc.)
* **Traces, metrics, and logs** correlation
* **Console exporter** for local debugging
* **Minimal configuration** via `appsettings.json` or environment variables
* **Production-ready** with configurable endpoints and service names

### Try Jaeger with Docker Compose

Run `docker compose up -d jaeger` from the repository root. The demo uses
Jaeger 2 with OTLP enabled on ports 4317 (gRPC) and 4318 (HTTP).
Use `http://localhost:4317` for a host process or `http://jaeger:4317`
for SlimFaas on the Compose network. Open the [Jaeger UI](http://localhost:16686)
to inspect traces. Scripts that list services should use `/api/v3/services`
when upgrading from Jaeger 1.

---

## 📖 Configuration Parameters

> Configuration can be provided through `appsettings.json` or environment variables.

| Parameter | Required    | Type         | Purpose                                                                                   | Notes                                                | Example |
|-----------|-------------|--------------|-------------------------------------------------------------------------------------------|------------------------------------------------------|---------|
| `Enable` | ✅ Yes       |  Boolean     | Enable/disable OpenTelemetry instrumentation                                              | Set to `false` to completely disable telemetry       | `true` |
| `ServiceName` | Optional    | String       | Name of the service for tracing                                                           | Helps identify traces in your observability platform | `"SlimFaas"` |
| `Endpoint` | Conditional | String (URL) | OTLP exporter endpoint (gRPC)                                                             | Required if `Enable` is `true`                       | `"http://localhost:4317"` |
| `EnableConsoleExporter` | Optional    | Boolean      | Export to console for debugging                                                           | Useful for local development                         | `false` |
| `ExcludedUrls`        |  Optional   | string array | List of URL path prefixes to exclude from tracing |                | `["/health", "/metrics"]` |

**Configuration Priority (default behavior):**
1. The `OpenTelemetry` configuration section, including `OpenTelemetry__*` environment overrides of `appsettings.json`
2. Environment variables `OTEL_SERVICE_NAME` and `OTEL_EXPORTER_OTLP_ENDPOINT` (fallback if configuration values are not specified)
3. If `Enable` is `true` and no `Endpoint` is found in either configuration or environment variables, the OpenTelemetry default value will be used.

---

## 📦 Quick Start

### appsettings.json Configuration

```json
{
  "OpenTelemetry": {
    "Enable": true,
    "ServiceName": "SlimFaas",
    "Endpoint": "http://localhost:4317",
    "EnableConsoleExporter": false,
    "ExcludedUrls": ["/health", "/metrics", "/swagger"]
  }
}
```

### Environment Variables

```bat
:: Windows Command Prompt
set OpenTelemetry__Enable=true
set OpenTelemetry__ServiceName=SlimFaas
set OpenTelemetry__Endpoint=http://localhost:4317
set OpenTelemetry__EnableConsoleExporter=false
set OpenTelemetry__ExcludedUrls__0=/health
set OpenTelemetry__ExcludedUrls__1=/metrics

```

```bash
# Linux/macOS
export OpenTelemetry__Enable=true
export OpenTelemetry__ServiceName=SlimFaas
export OpenTelemetry__Endpoint=http://localhost:4317
export OpenTelemetry__EnableConsoleExporter=false
export OpenTelemetry__ExcludedUrls__0=/health
export OpenTelemetry__ExcludedUrls__1=/metrics
```

---

## 🔌 What is Collected

### Traces

SlimFaas automatically instruments:
- ✅ **HTTP requests** via ASP.NET Core instrumentation. URLs specified in `ExcludedUrls` are filtered from tracing based on **case-insensitive path prefix matching**. For example, `/health` will exclude `/health`, `/health/live`, `/health/ready`, etc.
- Empty or missing `ExcludedUrls` configuration will use the default values `["/health", "/metrics"]`
- ✅ **HTTP client calls** to functions and external services

### Logs

- ✅ **Application logs** exported via OTLP
- **Note**: URL filtering does **not** apply to logs; all logs are collected regardless of `ExcludedUrls`

### Metrics

Exported metrics include:
- ✅ **ASP.NET Core metrics**: request duration, request count, etc.
- ✅ **HTTP client metrics**: outbound request duration and count
- **Note**: URL filtering does **not** apply to metrics; all metrics are collected regardless of `ExcludedUrls`

---

## 🐛 Debugging with Console Exporter

For local development and debugging, enable the console exporter:

```json
{
  "OpenTelemetry": {
    "Enable": true,
    "ServiceName": "SlimFaas",
    "Endpoint": "http://localhost:4317",
    "EnableConsoleExporter": true,
    "ExcludedUrls": ["/health", "/metrics", "/swagger"]
  }
}
```

This will output telemetry data directly to the console alongside the OTLP export.

---

**Enjoy distributed tracing with SlimFaas!** 🚀


## External autoscaling sources

Existing `slimfaas_autoscaler_*` and `slimfaas_metrics_scrape_*` names and labels remain
unchanged. External sources additionally expose:

| Metric | Meaning |
|---|---|
| `slimfaas_scaler_source_available` | Last external scrape succeeded (1/0) |
| `slimfaas_scaler_source_last_success_unixtime` | Last successful scrape timestamp |
| `slimfaas_scaler_source_scrapes_total` | Scrape outcomes, with a bounded `state` label |
| `slimfaas_scaler_trigger_valid` | Latest trigger evaluation is usable (1/0), including freshness |
| `slimfaas_scaler_trigger_state` | One active state: Valid, Unavailable, Timeout, InvalidMetric, Stale or Misconfigured |
| `slimfaas_scaler_trigger_value` | Latest usable trigger value |
| `slimfaas_scaler_trigger_desired_replicas` | Recommendation before aggregate policies |

Source metrics carry `function`, `source`, `provider`; trigger metrics also carry `metric`.
Source/trigger series are removed when configuration removes them; a former leader marks
its sources unavailable. URLs and PromQL queries are never metric labels. An invalid trigger publishes value zero
alongside `valid=0`; zero in that diagnostic gauge is not a scaling instruction.
Use the existing function desired/current/ready replica gauges for final decisions.

See [configuration and failure behavior](autoscaling.md#external-metrics-and-opt-in-wake-up).


## Interactive scaling diagnostics

Open **Views → Scaling** to inspect real trigger values, source health, policy/stabilization constraints and replica application outcomes. The view reads structured decisions from the leader; it does not scrape Prometheus supervision metrics to reconstruct decisions. Existing metric names and labels are preserved.

Playground previews emit no production scaling telemetry and do not extend real decision histories. Their results and capture time are returned directly to the browser. The bounded live journal is for recent troubleshooting rather than persistent audit storage; use your existing metrics/logs pipeline for longer retention. See [Scaling diagnostics and playground](user-interface.md#scaling-diagnostics-and-playground).


## Application HTTP metrics

Scrape `/metrics` for the two Prometheus series below. Both use `direction` (`incoming` or `outgoing`) and `protocol` (for example `HTTP/1.1` or `HTTP/2`). They exclude Raft and omit function names and pod IPs.

- `slimfaas_application_http_requests_total` counts incoming requests and upstream responses at header arrival, using the observed version. Incoming requests include probes and metric scrapes. Failed negotiation has no upstream response.
- `slimfaas_application_http_connections` counts open connections, including idle pooled sockets. Several simultaneous HTTP/2 streams may share one socket.

## Function activity

The `SlimFaas.Activity` meter has four instruments. Each gateway exports
these cumulative values through `/metrics` without function or node labels.

| Instrument | Prometheus series | What it measures |
| --- | --- | --- |
| `read_barrier` | `slimfaas_activity_read_barrier_count` and `_sum` | Successful activity barriers and their total elapsed milliseconds, including leader discovery, local application and lease checks |
| `keys` | `slimfaas_activity_keys` | Requested keys examined in completed snapshot reads, including absent and expired keys |
| `checkpoints` | `slimfaas_activity_checkpoints` | Completed writes of individual last-call timestamps |
| `peer_checks` | `slimfaas_activity_peer_checks` | Outbound activity checks attempted before reducing replicas, shared by all candidates in the pass |

For a stable inventory, divide the increase in keys by the increase in barrier
count over complete passes. A gateway tracking 100 functions should report a
ratio of 100. A scrape during a pass can split the two increments. A barrier
count alone cannot tell you the number of network messages or Raft entries.
Compare checkpoints with [SlimData batch diagnostics](slimdata-unified-batching.md)
to see how many operations share a committed entry.

## HTTP admission

The `SlimFaas.Admission` meter records `wait` and `sample_age` histograms in milliseconds, `scrape_bytes`, `rejections` by HTTP status and `uncertain` for ambiguous backend completion. `peer_requests` counts outbound internal admission exchanges. `peer_payload_bytes` sums serialized request and response bytes at the follower, excluding HTTP framing, headers and retransmissions. Use the `slimfaas_admission_` prefix on `/metrics`. No request IDs, tokens, pod addresses or queries appear as labels. Review increases in uncertainty alongside gateway logs and pod lifecycle events before replacing an unresponsive worker.

## SlimData HTTP metrics

`slimfaas_slimdata_http_requests_total` counts incoming requests on the private peer port by `operation` and negotiated `protocol`. Operations are `batch`, `files`, `protocol`, `raft` and `membership`. These counts include rejected requests. During normal operation, batches, file transfers and protocol checks prefer HTTP/2. Raft messages and membership announcements use HTTP/1.1.

To check the negotiated protocols across the cluster, use the following PromQL query.

```promql
sum by (operation, protocol) (rate(slimfaas_slimdata_http_requests_total[5m]))
```

## Durable Stream delivery

The `SlimFaas.Streams` activity source records Stream operations. Delivery spans
include `messaging.destination.name`, `messaging.message.id` and `slimfaas.stream.*`
attributes for mode, event, attempt, replica, target count, removals and outcome
when available. The meter of the same name exports the following instruments.

| Instrument | Meaning |
| --- | --- |
| `slimfaas.stream.events` | Operations by `mode` and `event`, including delivery, redelivery, callback wait, target ACK and function ACK |
| `slimfaas.stream.targets` | Target count sampled at each reservation |
| `slimfaas.stream.targets.removed` | Targets removed after disappearance |

A `stream_target_ack` records progress toward a function ACK. Use `stream_ack`
for the committed function outcome. Message and replica identities stay out of
metric labels. Inspect [retained deliveries](streams.md#observe-without-consuming)
for the current durable state.

## SlimData local snapshots

Use `slimdata_process_id` and process start time to delimit a node lifetime.
The `slimdata_snapshot_mode` gauge is 0 for standard full snapshots, 1 for
overlapping full writes, 2 for incremental writes, 3 for sequential block
writes and 4 for adaptive snapshots. Modes 1, 3 and 4 are Local benchmark
experiments. The gauge describes the requested mode. In depth runs the
`SnapshotPathV1` publication log identifies the actual writer and its counters.
`slimdata_snapshot_written_blocks_total` counts newly written queue blocks
in published local snapshots, excluding skipped ranges and unbatched entries.
`slimdata_snapshot_overlap_entries_total` counts Raft entries that finish
applying while an earlier local writer task is still outstanding.
`slimdata_snapshot_waits_total` counts joins that observed an incomplete task.

`slimdata_snapshot_block_writers_total` counts local writers using the queue
block encoder. Compare `slimdata_snapshot_clone_attempts_total` with
`slimdata_snapshot_clones_total` for fallback. The first snapshot on fresh
storage has no source. Unsupported platforms can have block writers without
clone attempts. `slimdata_snapshot_compared_bytes_total` counts the lengths
of complete blocks submitted for equality checks. It can be nonzero even
when no bytes are reused.

The diagnostics worker samples process totals at five-second intervals.
Use deltas within one process lifetime. `slimdata_snapshot_capture_seconds_total`
measures immutable root capture. `slimdata_snapshot_serialize_seconds_total`
includes encoding and buffered writes. `slimdata_snapshot_flush_seconds_total`
covers final truncation, flushing and synchronization.
`slimdata_snapshot_publish_seconds_total` includes the rename and directory
sync. `slimdata_snapshot_wait_seconds_total` measures waiting for the writer
on the apply path and can overlap serialization and flush.
`slimdata_snapshot_restore_seconds_total` measures local snapshot decoding
and installation at startup, excluding WAL replay.

`slimdata_snapshot_published_total` counts local publications,
`slimdata_snapshot_published_bytes_total` sums their logical sizes and
`slimdata_snapshot_reused_bytes_total` counts byte-identical ranges skipped
on private clones. Measure physical writes separately at the OS level.
`slimdata_process_allocated_bytes_total` estimates cumulative managed allocation.
`slimdata_state_queue_head_age_seconds` is the maximum age among FIFO heads.

## SlimData Raft progress

Raft transition messages use the structured fields `LastLogIndex`,
`CommittedLogIndex` and `AppliedLogIndex`, consistent with membership diagnostics.
Each diagnostics pass reuses one sample of these indexes and batch statistics
for its gauges and log messages.

SlimFaas exposes `slimdata_raft_progress_stalled` on each node's `/metrics` endpoint,
independently of OTLP configuration. It is 1 if the local WAL contains unapplied
entries and the applied index has stayed unchanged for at least 30 seconds.
The existing five-second sampler uses a monotonic clock; detection can therefore
arrive one sampling interval after the threshold. It is 0 during inactivity
without pending entries, during shorter delays, and when the applied index is
unavailable. Progress, drained backlog, or a rewound log resets the observation.

A warning records the transition into a stall, including leader endpoint, term,
last/committed/applied indexes, queued batches and snapshot/restore activity. An
information log records when the indication clears. Enable `Information` for
`SlimFaas.Workers.SlimDataDiagnosticsWorker` to retain that second transition.
The gauge has no additional labels and does not trigger an automatic restart or
change `/ready`. Pending entries can be uncommitted during quorum loss, so this
signal alone does not establish data corruption or a root cause.

An idle journal does not establish cluster availability. The following gauges
have no additional labels and are sampled every five seconds:

| Metric | Meaning |
|---|---|
| `slimdata_raft_has_leader` | 1 when this node knows a leader, otherwise 0. |
| `slimdata_raft_consensus_unavailable_duration_seconds` | Monotonic duration since this node first observed a missing leader or unavailable consensus; resets when both recover. |

Unlike the local progress gauge, these signals detect consensus loss even when
last, committed and applied indexes are equal. A newly elected leader without
consensus does not reset the duration. Process restart resets the observation;
it does not prove recovery. Example PromQL alert condition:

```promql
slimdata_raft_consensus_unavailable_duration_seconds >= 30
```

Availability changes produce structured logs with leader, term and all three
indexes; persistent unavailability produces a reminder every 60 seconds.
Recovery is logged at `Information` in `SlimFaas.Workers.SlimDataDiagnosticsWorker`.
The readiness wait loop keeps its 500 ms polling interval but limits identical
warnings to once per 60 seconds across concurrent waiters. Changed protocol
reasons and new outages are reported immediately.

Use `/ready` for readiness and `/health` for liveness. A 200 response from
`/health` does not imply a working Raft cluster. Keep discovery available to
unready peers without sending application traffic to them; see
[Kubernetes probes and discovery](get-started-kubernetes.md#readiness-and-raft-discovery).

When pods remain alive but writes stop, collect the following **from every node**
before restarting anything:

1. Image version/digest, pod name, restart count and the incident time window.
2. The first exceptions preceding the stall, plus Raft election, snapshot, restore
   and progress-transition logs. Retain previous-container logs if available.
3. Leader endpoint and all Raft indexes, consensus/lease state, apply lag, snapshot
   state and batch queue depth. Take several samples to establish whether they move.
4. Pod events and CPU, memory, disk capacity/latency and network observations.

For a native local cluster, capture node metrics and leader responses with:

```bash
mkdir -p raft-diagnostics
for port in 30021 30022 30023; do
  curl --fail --max-time 5 "http://127.0.0.1:$port/metrics" \
    > "raft-diagnostics/metrics-$port.txt"
done
for port in 3262 3263 3264; do
  curl --fail --location --max-time 5 "http://127.0.0.1:$port/SlimData/leader" \
    > "raft-diagnostics/leader-$port.txt"
done
```

In Kubernetes, use your existing authenticated log/metrics collection or port
forwards for each pod. Do not rely solely on a load-balanced endpoint: one healthy
node can hide a peer's stalled applied index. See [SlimData recovery](how-it-works.md#slimdata-recovery).
