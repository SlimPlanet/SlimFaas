# SlimFaas Autoscaling Guide

[Durable Streams](streams.md#counters-and-scaling) provide a native per-function
`stream_work` signal without an exporter. Its `AverageValue` target is
`ceil(work / NumberParallelRequestPerPod)`. For example, two outstanding
messages with one slot per replica request two replicas, regardless of how
many are running. Scaling policies apply even with an empty `Triggers` list.
Passive history and dashboard reads create no demand.

> End-to-end autoscaling for SlimFaas functions:
> **HTTP activity & schedules + PromQL metrics, with opt-in external-metric wake-up**

---

## Table of contents

1. [Overview](#overview)
2. [Core concepts](#core-concepts)
3. [Autoscaling architecture](#autoscaling-architecture)
4. [Configuring `0 → N` scale (HTTP history + schedule)](#configuring-0--n-scale-http-history--schedule)
5. [Configuring `N → M` scale (Prometheus AutoScaler)](#configuring-n--m-scale-prometheus-autoscaler)
6. [PromQL support & current limitations](#promql-support--current-limitations)
7. [Metrics scraping internals](#metrics-scraping-internals)
   - [Adaptive scraping and per-pod routing](#adaptive-scraping)
8. [Debug HTTP endpoints](#debug-http-endpoints)
9. [Decision algorithm details](#decision-algorithm-details)
10. [Configuration examples](#configuration-examples)
11. [Best practices](#best-practices)
12. [Observability & debugging](#observability--debugging)
13. [FAQ](#faq)
14. [External metrics and opt-in wake-up](#external-metrics-and-opt-in-wake-up)
15. [Explain and preview a decision](#explain-and-preview-a-decision)
16. [Using SlimFaas with a Kubernetes HorizontalPodAutoscaler](#using-slimfaas-with-a-kubernetes-horizontalpodautoscaler)

---

## Overview

SlimFaas combines **two complementary autoscaling systems**:

1. **`0 → N` scaling (wake-up from zero)**
   Driven by:
    - HTTP call history (in-memory + database),
    - optional **schedule configuration** (wake-up times, scale-down timeouts),
    - **function dependencies** (`DependsOn`).

   This remains the default wake-up mechanism. External sources can also wake a function when `ScaleFromZero: true` is explicitly configured.

2. **`N → M` scaling (Prometheus AutoScaler)**
   Driven by:
    - a Prometheus metrics scraping worker,
    - a small PromQL evaluator,
    - an `AutoScaler` that computes the desired number of replicas based on metrics.

   Existing triggers run when `replicas > 0`. Triggers referencing an external source can also run at zero when `ScaleFromZero: true`.

You can also use a Prometheus metric to decide **which running pods can take
the next request**. [Adaptive scraping](#adaptive-scraping) refreshes those
per-pod readings more often as workers approach their limits.

After an election or loss of consensus, SlimFaas defers reductions until the
leader has [synchronized activity](how-it-works.md#synchronizing-function-activity)
for all functions influencing that decision. A failed or overdue pass also
suspends reductions. Wake-up and dependency ordering continue during recovery.
The preview reports `MissingGateway` for incomplete local coverage. Only
live reductions trigger the final check of other gateways for active HTTP
calls, so a preview can recommend a reduction that the leader then holds.

All proposed reductions in a pass share the same peer check. After waiting,
the leader checks the current workload, idle minimum, dependencies, admission
reports, durable stream demand and metric validity again. A missing target,
a replaced or expired metric sample, or a different recommendation defers
the affected reduction. This second calculation uses the preview policy
without spending a second scaling budget. Increases can start before the
peer replies arrive.

When the Prometheus-based AutoScaler is enabled for a function (`SlimFaas/Scale` has at least one trigger), **scale-to-zero is allowed only if both systems agree**: the HTTP/schedule logic must decide that the function can go down to `MinIdleReplicas = 0`, *and* the metrics-based AutoScaler must also compute a desired replica count of `0`. If metrics still indicate that capacity is needed (`desired > 0`), SlimFaas keeps at least one replica running even if HTTP activity is idle. An empty `Triggers` list disables this metric veto.

Both systems are orchestrated by:

- `ReplicasService.CheckScaleAsync(namespace)`
- `ScaleReplicasWorker`, a background worker that calls `CheckScaleAsync` periodically on the master node.

---

## Core concepts

In SlimFaas, each function is represented by a Kubernetes `Deployment` and a set of **annotations** that drive autoscaling.

### Key properties (conceptual)

For each function (deployment):

- **Current replicas**
  The current number of pods, as seen by SlimFaas.

- **`MinIdleReplicas`**
  Minimal number of pods allowed after scale-down. This can be `0` if you want **scale-to-zero**, or a positive value if you want to avoid full cold starts.

- **`MinActiveReplicas`**
  Minimum number of replicas while active, including when waking from a positive idle count. The default is `1`.

  Older manifests can use `ReplicasAtStart` for the active minimum and `ReplicasMin` for the idle minimum. The new names take precedence.

- **`TimeoutSecondBeforeSetReplicasMin`**
  Inactivity duration (based on HTTP history and schedule) before SlimFaas scales down the function to `MinIdleReplicas`.

- **`DependsOn`**
  List of other functions that this function depends on. SlimFaas can ensure dependencies are ready before waking up a function.

- **`Schedule`**
  Time-based configuration for:
    - **wake-up times** (treated as synthetic HTTP activity),
    - **time-dependent scale-down timeouts**.

- **`Scale`**
  Metrics-based autoscaling configuration, powered by Prometheus & PromQL, used for `N → M` scaling.

### How this is exposed in Kubernetes

Many of these properties are configured via **annotations** on your function `Deployment`, for example:

```yaml
apiVersion: apps/v1
kind: Deployment
metadata:
  name: fibonacci
  namespace: default
  annotations:
    SlimFaas/MinIdleReplicas: "0"
    SlimFaas/MinActiveReplicas: "1"
    SlimFaas/TimeoutSecondBeforeSetReplicasMin: "300"
    SlimFaas/DependsOn: '["another-func-a","another-func-b"]'
    SlimFaas/Schedule: >
      {
        "TimeZoneID": "Europe/Paris",
        "Default": {
          "WakeUp": [ "08:00", "13:30" ],
          "ScaleDownTimeout": [
            { "Time": "08:00", "Value": 1800 },
            { "Time": "19:00", "Value": 300 }
          ]
        }
      }
    SlimFaas/Scale: >
      {
        "ReplicaMax": 10,
        "Triggers": [],
        "Behavior": {}
      }
spec:
  replicas: 1
  # ...
```

> Note: when the `SlimFaas/Scale` annotation is not present (or is invalid), the Prometheus-based AutoScaler is simply disabled for that function.

---

## Autoscaling architecture

### High-level diagram

```mermaid
flowchart LR
  R[ReplicasService.CheckScaleAsync]
  SW[ScaleReplicasWorker]
  K8S[(Kubernetes API)]

  subgraph HTTP_history["HTTP history and Schedule (0->N)"]
    H["History HTTP (in-memory + DB)"] --> R
    SC[Schedule config] --> R
    DP[DependsOn] --> R
  end

  subgraph Prometheus["Prometheus AutoScaler (N->M)"]
    MSW[MetricsScrapingWorker] --> MS[Metrics store]
    MS --> PQ[PromQL evaluator]
    PQ --> AS[AutoScaler]
    AS --> ASS[AutoScalerStore]
  end

  SW --> R
  R -- scale 0->N / N->0 --> K8S
  R -- desiredReplicas N->M --> K8S

```

- `ScaleReplicasWorker` periodically calls `CheckScaleAsync` if the node is the master.
- `ReplicasService.CheckScaleAsync`:
    1. Computes a **desired replica count** using the **HTTP/schedule based system** (`0 → N` / `N → 0`).
    2. If the function already has `replicas > 0` and at least one `SlimFaas/Scale` trigger, it invokes the **Prometheus AutoScaler** to adjust `N → M` and, when `MinIdleReplicas = 0`, to confirm whether scale-to-zero is actually allowed.

---

## Configuring `0 → N` scale (HTTP history + schedule)

The `0 → N` system is responsible for:

- **Scaling down** to `MinIdleReplicas` after inactivity,
- **Waking up** functions to `MinActiveReplicas` based on:
    - HTTP activity,
    - schedule,
    - dependencies.

### Inactivity timeout → scale down to `MinIdleReplicas`

SlimFaas measures the time since the last HTTP activity (or synthetic activity from schedule/dependencies).

Key annotations:

```yaml
metadata:
  annotations:
    SlimFaas/MinIdleReplicas: "0"                         # minimum replicas after scale-down (can be 0)
    SlimFaas/MinActiveReplicas: "1"                     # replicas after wake-up from zero
    SlimFaas/TimeoutSecondBeforeSetReplicasMin: "300" # seconds of inactivity before scale-down
```

Behavior (simplified):

- SlimFaas computes a last activity timestamp for each function:
    - from HTTP history,
    - plus schedule wake-up events,
    - plus the dependencies’ activity if relevant.
- If:

  ```text
  lastActivity + TimeoutSecondBeforeSetReplicasMin < now
  ```

  then SlimFaas **proposes** scaling the function down to **`MinIdleReplicas`**.

If `MinIdleReplicas` is `"0"`, this gives you **scale-to-zero** when the Prometheus AutoScaler is disabled.
If `MinIdleReplicas` is `"0"` **and** `SlimFaas/Scale` contains at least one trigger, SlimFaas will actually scale to zero **only if the metrics-based AutoScaler also agrees that `desiredReplicas` is `0`**. If the metrics say that some capacity is still needed (`desired > 0`), SlimFaas keeps at least one replica running (or more, according to the metrics). A `SlimFaas/Scale` configuration with `Triggers: []` leaves scale-to-zero under HTTP/schedule control.

### Wake-up `0 → N` (from zero or below minimum)

A request through SlimFaas or a scheduled wake-up restores the active minimum
once dependencies are ready. For example, a function with an idle minimum of
one and an active minimum of two scales from one to two. A higher metric
recommendation can request more replicas. Without a metrics rule, SlimFaas
keeps an active deployment at its current count when it already meets the minimum.

### Time-based schedule (wake-up & scale-down timeout)

The `SlimFaas/Schedule` annotation lets you:

- Declare **wake-up times** (treated as “calls”),
- Configure **different scale-down timeouts by time of day**.

Annotation example:

```yaml
metadata:
  annotations:
    SlimFaas/Schedule: >
      {
        "TimeZoneID": "Europe/Paris",
        "Default": {
          "WakeUp": [
            "08:30"
          ],
          "ScaleDownTimeout": [
            { "Time": "08:30", "Value": 3600 },
            { "Time": "18:30", "Value": 300 }
          ]
        }
      }
```

- `TimeZoneID`: IANA time zone ID.
- `WakeUp`: list of `HH:mm` times when the function is considered active (even without HTTP calls).
- `ScaleDownTimeout`: list of local-time windows. Each can override `Value` (inactivity seconds), `MinActiveReplicas` and `MinIdleReplicas`. Omitted fields use the deployment defaults. See the [worked example](functions.md#8-scheduling-function-wake-up-and-scale-down).

This allows you, for example:

- Large timeout in business hours (keep pods warm),
- Short timeout at night (aggressive scale-down).

---

## Configuring `N → M` scale (Prometheus AutoScaler)

The Prometheus-based AutoScaler is activated by adding a `SlimFaas/Scale` annotation on the function’s Deployment. For configurations without `ScaleFromZero: true`, it runs only when the function has at least one pod.

### `SlimFaas/Scale` annotation structure (JSON)

The annotation is a JSON `ScaleConfig`:

```yaml
metadata:
  annotations:
    SlimFaas/Scale: >
      {
        "ReplicaMax": 20,
        "ScrapeIntervalMilliseconds": 1000,
        "Triggers": [
          {
            "MetricType": "AverageValue",
            "MetricName": "rps_per_pod",
            "Query": "sum(rate(http_server_requests_seconds_count{namespace=\"${namespace}\",job=\"${app}\"}[1m]))",
            "Threshold": 50
          }
        ],
        "Behavior": {
          "ScaleUp": {
            "StabilizationWindowSeconds": 0,
            "Policies": [
              { "Type": "Percent", "Value": 100, "PeriodSeconds": 15 },
              { "Type": "Pods",    "Value": 4,   "PeriodSeconds": 15 }
            ]
          },
          "ScaleDown": {
            "StabilizationWindowSeconds": 300,
            "Policies": [
              { "Type": "Percent", "Value": 50, "PeriodSeconds": 30 }
            ]
          }
        }
      }
```

Main fields:

- `ReplicaMax`
  Maximum number of pods SlimFaas may ever scale this function to. `null` means no hard cap.

- [`HttpDemand`](#http-demand)
  Optional mode for the built-in HTTP trigger when admission selects pods.

- `ScrapeIntervalMilliseconds`
  Optional scrape cadence for this function, from `1000` to `300000` milliseconds.
  When omitted, the global `SlimFaas:MetricsScraping:ScrapeIntervalMilliseconds`
  value is used. A one-second cadence is useful for sub-second work whose pressure
  peaks can disappear between global five-second scrapes.

- `Triggers`
  List of metrics-based scaling rules.

  Each trigger has:

    - `MetricType`: `"AverageValue"` or `"Value"`.
        - `"AverageValue"`: threshold is interpreted as **target per pod**.
        - `"Value"`: threshold is interpreted as **target for the total sum**.
    - `MetricName`: human-readable metric name (for doc / logs).
    - `Query`: PromQL query that **must return a scalar** (single numeric value).
    - `Threshold`: target value for the metric (per pod or total, depending on `MetricType`).

- `Behavior`
  Configuration of scale-up / scale-down behavior:
    - `ScaleUp`: policies and stabilization for increasing replicas.
    - `ScaleDown`: policies and stabilization for decreasing replicas.

### Scaling formula (HPA/KEDA-style)

For each trigger, the AutoScaler computes according to `MetricType`:

```text
AverageValue: desiredReplicasTrigger = ceil(currentMetric / Threshold)
Value:        desiredReplicasTrigger = ceil(currentReplicas * (currentMetric / Threshold))
```

Then:

- If **multiple triggers** are configured:
    - The AutoScaler takes the **maximum** of all `desiredReplicasTrigger`.

- The result is then constrained by:
    - `MinIdleReplicas` and `ReplicaMax`,
    - scale-up / scale-down policies,
    - stabilization windows.

If all triggers are invalid (NaN, Inf, negative, invalid PromQL, etc.), the AutoScaler **keeps the current replica count**, only clamping it between `MinIdleReplicas` and `ReplicaMax`. With multiple triggers, a valid trigger may still scale up while any invalid trigger blocks scale-down. This prevents incomplete telemetry from removing capacity. Before scaling, the leader checks whether a newer scrape superseded each external observation. A failure immediately invalidates an earlier zero even within its freshness window. Other healthy triggers can still request a scale-up.

#### Interaction with scale-to-zero

When `MinIdleReplicas` is `0` and a `SlimFaas/Scale` configuration has at least one trigger:

- The HTTP/schedule system may **propose** going down to `MinIdleReplicas = 0` after inactivity.
- The metrics-based AutoScaler then decides whether this is actually allowed:
    - If it computes `desiredReplicas <= 0`, SlimFaas scales the function **to 0**.
    - If it computes `desiredReplicas > 0`, SlimFaas keeps **at least one replica** running (or more, according to `desiredReplicas`), even if HTTP activity is idle.

This provides an extra safety net against scaling to zero when metrics show that work may still be pending (for example due to queue length, high latency, etc.).

### Policies and stabilization

The `Behavior.ScaleUp.Policies` and `Behavior.ScaleDown.Policies` define how fast the scaler is allowed to change the number of pods:

```json
"Behavior": {
  "ScaleUp": {
    "StabilizationWindowSeconds": 0,
    "Policies": [
      { "Type": "Percent", "Value": 100, "PeriodSeconds": 15 },
      { "Type": "Pods",    "Value": 4,   "PeriodSeconds": 15 }
    ]
  },
  "ScaleDown": {
    "StabilizationWindowSeconds": 300,
    "Policies": [
      { "Type": "Percent", "Value": 50, "PeriodSeconds": 30 }
    ]
  }
}
```

Conceptually:

- For **scale-up**:
    - Each policy defines a **maximum allowed increase** (either percentage or absolute pod count).
    - SlimFaas picks the **most aggressive** policy (maximum allowed increase).
    - `PeriodSeconds` is a budget consumed by the previous **steps produced by the policies**
      within the window. A wake-up to `MinActiveReplicas` triggered by HTTP activity, a
      schedule or dependency demand is not such a step (the policies did not produce that
      count): the first metric-driven scale-out after a scale-from-zero is evaluated as soon
      as the metrics exceed the threshold, without waiting for the period to elapse. A
      metric-driven scale from zero (external source with `ScaleFromZero: true`) is a
      policy step and consumes the budget like any other. The wake-up is still recorded
      as an accepted addition for the scale-down budgets below.

- For **scale-down**:
    - Each policy defines a **maximum allowed decrease**.
    - SlimFaas picks the **most conservative** policy (smallest allowed decrease).
    - `PeriodSeconds` is a rolling budget, shared by successive decisions. A change
      stops consuming that budget when its age reaches the configured period.
      For example, `Pods: 1` over 10 seconds allows `10 → 9`, then holds at 9
      until that removal expires before allowing `9 → 8`.
    - The budget counts accepted replica changes, using the count before and after
      the orchestrator's response and the time it was accepted. Failed writes,
      unchanged counts, and recommendations blocked by an activity floor or
      infrastructure protection do not consume capacity-change budget.
    - For `Percent`, SlimFaas reconstructs the replica count at the start of each
      policy's window as `current + removed - added`. The quota is
      `floor(periodStartReplicas × Value / 100)`, minus the replicas already
      removed in that window. A scale-up does not refund removals. For example,
      50% of 10 allows five removals in total, even if spread across several decisions.
      Floor rounding is conservative: 50% of 3 allows one removal, and 50% of 1
      allows none. Use a suitable policy such as 100% if the last replica must sleep.
    - Each policy uses its own period. An exhausted policy contributes **zero**
      to the minimum and blocks further reduction, even if another policy has
      budget left. `PeriodSeconds: 0` applies the limit independently on each
      decision, without a rolling budget.

- `StabilizationWindowSeconds`:
    - For scale-down, SlimFaas uses the highest recommendation in the window to
      delay reductions. Stabilization can hold the current replica count but
      cannot increase it. For example, if a burst calls for 10 replicas and the
      scale-up policy allows only 1 → 2 before demand drops, stabilization
      holds at 2 until the high recommendation expires.
    - Every recommendation refreshes this history, even when the replica count
      does not change. The scale-down window therefore starts when demand falls,
      not when the last scale-up happened.
    - For scale-up, you can also use a stabilization window, but the default is usually `0`.

Replica-change history is bounded and held in memory on each SlimFaas node;
it is not persisted or replicated across leader changes. The dashboard playground
uses a frozen copy of this same history and does not consume or refresh budgets.

---

## PromQL support & current limitations

SlimFaas embeds a **small PromQL evaluator** that is focused on autoscaling use cases.
It supports a **restricted but practical subset** of PromQL, and always evaluates the
query to a **single scalar** that can be used by the AutoScaler.

> If a query cannot be parsed, or ultimately evaluates to `NaN` / `Infinity`,
> the AutoScaler treats it as “no data” and keeps the current replica count
> (subject to `MinIdleReplicas` / `ReplicaMax`).

### Supported query patterns

#### 1. Instant and range selectors

- **Instant selector**

  ```promql
  http_server_requests_seconds_count{namespace="default", job="fibonacci"}
  ```

  The evaluator loads all time series that match the metric name and label filters,
  and keeps the latest value per series.

- **Range selector** (used with functions like `rate`, `max_over_time`, etc.)

  ```promql
  http_server_requests_seconds_count{namespace="default", job="fibonacci"}[1m]
  ```

  At evaluation time `t`, a range selects samples in `(t - window, t]`.
  For example, at 12:01:00 a one-minute range excludes 12:00:00 and includes
  12:01:00. Instant selectors use the latest sample within their lookback.
  Neither selector reads future samples. Durations accept positive whole
  seconds, minutes and hours, such as `15s`, `5m` and `1h`.

- **Label matchers** support `=`, `!=`, `=~` and `!~`. Regexes match the entire
  label value. A missing label compares as the empty string. For example,
  `jobs_pending{queue!="emails"}` includes series without a `queue` label.
  Double-quoted values can contain commas and escaped quotes or backslashes.
  POSIX classes such as `[[:digit:]]` and Perl classes such as `\d`, `\w`
  and `\s` use RE2's ASCII ranges. In PromQL text, write
  `code=~"\\d{3}"` or `code=~"[[:digit:]]{3}"` to match three ASCII digits.
  Use `[^[:digit:]]` to complement a POSIX class. The compiler reports an
  unsupported class name or inner negation such as `[[:^digit:]]`.

#### 2. Arithmetic and comparisons

Arithmetic operators `+`, `-`, `*` and `/` work on scalars and per-series values.
By default, two vectors match on their labels and scrape target. An explicit
`on(queue)` matches on the listed exported labels. `ignoring(zone, source)`
matches on the remaining exported labels. Both forms return those matching
labels and drop the implicit scrape-target identity. Unmatched series drop
out. Aggregate to one series per matching key on each side first. An ambiguous
match produces a query error. Function and external-source scoping still apply.

For example, if an exporter provides queue backlog and total worker slots,
this query returns backlog per slot for each queue. The explicit outer
`max` selects the busiest queue for the scaler. A floor of one slot allows
a measured zero-capacity queue to signal demand. A missing capacity series
leaves that queue unmatched.

```promql
max(
  sum by (queue) (jobs_pending)
  / on (queue)
  clamp_min(max by (queue) (worker_slots), 1)
)
```

A comparison (`==`, `!=`, `<`, `<=`, `>`, `>=`) filters samples.
Add `bool` to return 1 or 0 for each match. Scalar-to-scalar comparisons require `bool`.

```promql
sum(slimfaas_function_queue_ready_items >= bool 10)
```

#### 3. Counter rates and increases

```promql
sum(rate(http_server_requests_seconds_count{namespace="default", job="fibonacci"}[1m]))
```

`rate` computes a per-second increase per series, accounts for counter resets
and extrapolates towards the range boundaries using the observed scrape
spacing. Extrapolation stops at the estimated zero point of a counter.
`increase` gives the corresponding increase over the window. `irate` uses
only the last two samples. All three need at least two samples inside the
range. Choose a window longer than the scrape interval, with room for missed
scrapes. Apply `rate` before summing counters so resets remain visible.

#### 4. Aggregation and grouping

`sum`, `min`, `max`, `avg` and `count` aggregate per-series results. Use
`by (label, ...)` before or after the argument to retain grouping labels.
For example, `max(sum by (queue) (jobs_pending))` returns the backlog of the
busiest queue. Use `without (instance, pod)` to keep every other exported
label. For example, `max without (instance, pod) (jobs_pending)` takes one
backlog reading per queue when several replicas report the same queue.
Empty input produces no observation, including for `sum`.

`min` and `max` keep the numeric samples in a group that also contains
`NaN`. A group containing only `NaN` returns `NaN`. Sums and averages use
compensated addition. Averages switch to an incremental calculation when a
finite mean would overflow an intermediate sum.

The autoscaler and debug API return one number. For compatibility, a final
vector normally sums its elements and a bare `max_over_time` takes the
largest series maximum. Write an explicit outer aggregation when combining
series. Ungrouped `sum`, `avg`, `min` and `max` accept a
single scalar for compatibility, and the variadic SlimFaas `min(a, b)` and
`max(a, b)` extensions remain available. `count` and grouped aggregations
require an instant vector. The compiler also checks function argument types
before registering metrics for collection.

#### 5. Histograms and `histogram_quantile()`

SlimFaas supports the standard Prometheus pattern for computing quantiles from histograms:

```promql
histogram_quantile(
  0.95,
  sum by (le) (
    rate(http_server_requests_seconds_bucket{namespace="default", job="fibonacci"}[1m])
  )
)
```

Supported semantics:

- The `_bucket` metric is treated as a **cumulative histogram**.
- `rate(...[win])` converts buckets to per-second rates.
- `sum by (le)` merges per-pod buckets into **global buckets per `le`**.
- `histogram_quantile(phi, …)` then applies Prometheus’ official algorithm
  to compute the `phi` quantile (e.g. `0.95` for p95).

The result is a **single scalar** representing the chosen quantile in seconds.

#### 6. `max_over_time()` on gauges

SlimFaas exposes several queue-related metrics as gauges, for example:

```promql
slimfaas_function_queue_ready_items{function="fibonacci"}
slimfaas_function_queue_in_flight_items{function="fibonacci"}
slimfaas_function_queue_retry_pending_items{function="fibonacci"}
```

You can use `max_over_time()` to look at the worst case in a recent window:

```promql
max_over_time(slimfaas_function_queue_ready_items{function="fibonacci"}[30s])
```

Semantics:

- For each matching series, the evaluator computes the **maximum value** in the window.
- The global result is the **maximum of all series maxima**.
- The output is a scalar, perfect for triggers such as “max queue length over 30s”.

This is particularly useful for queue-driven autoscaling.

Series identity is retained inside nested aggregations. This expression therefore adds
the recent maximum of every pod instead of returning only the busiest pod:

```promql
sum(max_over_time(work_inflight[10s]))
```

Autoscaler evaluations are scoped to the function being scaled. Identically named
application metrics exposed by another function cannot contribute to its desired replica count.
The three built-in queue gauges above are emitted by SlimFaas itself; evaluation also
includes those series from the `slimfaas` metrics source, restricted to the current
function's `function` label. This restriction also applies to unqualified selectors
and regular-expression label matchers.

Follow the [async backlog exercise](guided-tour.md#scale-from-n-to-m-with-an-async-backlog)
to observe requested and ready replicas increase under load, the queue drain, and
capacity decrease again. The supplied script checks the full transition.

### Practical examples for triggers

Here are a few ready-to-use patterns for `SlimFaas/Scale.Triggers[].Query`.

#### Example: total RPS per function

```jsonc
{
  "MetricType": "AverageValue",
  "MetricName": "rps_per_pod",
  "Query": "sum(rate(http_server_requests_seconds_count{namespace=\"${namespace}\",job=\"${app}\"}[1m]))",
  "Threshold": 20
}
```

Interpretation:

- The query returns the total RPS for the function.
- With `MetricType = "AverageValue"`, the AutoScaler treats `Threshold = 20`
  as “target 20 RPS **per pod**”.

#### Example: max queue length over 30 seconds

```jsonc
{
  "MetricType": "Value",
  "MetricName": "queue_max_30s",
  "Query": "max_over_time(slimfaas_function_queue_ready_items{function=\"${app}\"}[30s])",
  "Threshold": 200
}
```

Interpretation:

- If the maximum queue length over the last 30 seconds is 400 and the threshold is 200,
  the AutoScaler will aim for `desiredReplicas ≈ 2× currentReplicas` (subject to policies).

#### Example: p95 latency

```jsonc
{
  "MetricType": "AverageValue",
  "MetricName": "p95_latency",
  "Query": "histogram_quantile(0.95, sum by (le) ( rate(http_server_requests_seconds_bucket{namespace=\"${namespace}\",job=\"${app}\"}[1m]) ))",
  "Threshold": 0.500
}
```

Interpretation:

- The query computes the p95 latency in seconds.
- `Threshold = 0.500` means “keep p95 latency around 500ms per pod”.

### Current limitations & gotchas

- The API evaluates one instant and returns a single number. The supported
  range functions for gauges are `avg_over_time`, `min_over_time`,
  `max_over_time`, `sum_over_time`, `count_over_time` and `last_over_time`.
  Each sample in a time average has equal weight. For diagnostics,
  `present_over_time(jobs_pending[30s])` returns 1 per series with any
  sample, including a measured zero. An empty window returns no series.
  External metrics still require a healthy source and the latest scrape.
  Use the backlog gauge itself to scale on work.
- Histograms use classic cumulative float buckets with a numeric `le` label
  and a final `+Inf` bucket. A histogram needs at least two buckets and a
  nonzero observation count. Native histograms are outside this subset.
- Label selectors require a metric name. Regexes use the .NET non-backtracking
  engine. The supported grammar excludes set operators (`and`, `or`, `unless`),
  many-to-one modifiers (`group_left`, `group_right`), grouping or matching on `__name__`,
  subqueries, `offset`, `@`, and functions such as `predict_linear`.
- The autoscaler supplies its evaluation time. The debug API defaults to the
  latest stored timestamp and accepts `NowUnixSeconds` for a historical instant.
  A pure scalar expression can evaluate before the first scrape.
- A parse failure, empty result, or non-finite value produces an invalid
  trigger observation. A measured zero is valid. If all triggers are invalid,
  the autoscaler keeps the current replica count within `MinIdleReplicas` and `ReplicaMax`.

When upgrading, check triggers whose ranges previously included a sample
exactly at the lower boundary, and thresholds tuned to the old rate between
the first and last samples. Replay representative expressions through
`/debug/promql/eval` with a fixed evaluation time.

The same conformance fixture runs against the live-store and snapshot evaluators
in the .NET tests and against Prometheus from the repository root:

```sh
promtool test rules tests/SlimFaas.Tests/Kubernetes/Fixtures/promql-conformance.json
```

---

## Metrics scraping internals

The SlimFaas leader fetches metrics directly from HTTP endpoints. The autoscaler
uses a history of regular samples to decide how many replicas to run.
[Per-pod admission](functions.md#per-pod-admission) uses the latest reading from
each worker to decide whether it can accept another request.

### Adaptive scraping

**Keep using available capacity while a busy pod recovers.** Choose a Prometheus
gauge that reflects the resource your application runs out of first. For example,
one long inference request can fill a pod's KV cache even when the pod has
several free request slots.

The [streaming inference demo](guided-tour.md#route-streaming-inference-by-kv-cache-pressure)
uses the same PromQL expression, `max(demo_kv_cache_blocks)`, for two decisions.
It simulates the cache on a CPU.

| Decision | Scope | What happens when one worker reports 90 blocks |
| --- | --- | --- |
| Which pod can serve a new call? | `SlimFaas/Admission` evaluates each pod separately | At 80 blocks, that pod stops receiving new synchronous calls. Its open stream continues. Other eligible pods can take new calls. |
| How many pods should run? | `SlimFaas/Scale` evaluates the maximum across the function | With a target of 75 blocks, `ceil(90 / 75)` requests two replicas. |

As the first pod approaches the threshold, the leader checks it more often.
Once a sample shows 30 blocks or fewer, the cache rule reopens and the pod can
take work again if its other limits allow it. Leave enough headroom for usage
to grow between samples. A threshold on a sampled gauge cannot enforce a hard
memory limit.

#### Configure the intervals

Start with the [annotated workload](functions.md#per-pod-admission).
In `SlimFaas/Admission`, set `Sync.Mode` to `Local` or `Strict`, or enable
`Async.UseMetrics`. Supply a `Shared.MaxConcurrencyQuery` or at least one
`Shared.Rules` entry. Static limits alone require no admission scrapes.
Tune `Shared.ScrapeMs` in milliseconds within
`50 ≤ Pressure ≤ Active ≤ Idle ≤ 300000`. A longer idle interval saves work
between bursts but can leave the first request with an older capacity reading.

Admission works without a scaling trigger. If the autoscaler also needs the
same URL, the leader can share one GET when both checks are due. A faster
regular scrape interval can limit the savings. Admission-only samples stay
out of the autoscaler's history. At zero replicas, an independent
[external wake-up source](#external-metrics-and-opt-in-wake-up) can still be polled.

#### Estimate polling overhead

For 100 ready pods with one endpoint each, fixed 250 ms polling targets 400
scrapes per second. At idle, the default admission intervals target **95% fewer
scrapes**. The estimates below cover admission alone.

| Function state | Admission interval per target | Estimated scrapes/s |
| --- | --- | ---: |
| Scaled to zero | No pod to scrape | 0 |
| Idle, no pressure | `Idle` · 5 s | 20 |
| Serving requests, no pressure | `Active` · 1 s | 100 |
| One pod at capacity, 99 active, no callers waiting | `Pressure` · 250 ms on one pod, 1 s on the rest | 103 |
| Requests waiting for capacity | `Pressure` · 250 ms on all ready pods | 400 |

Estimate each group's rate as `targets × 1000 / interval_ms`. Response time,
jitter, backoff after failures and the concurrency limit affect actual rates.

#### Measure the trade-off

In the [mixed HTTP and streaming benchmark](reliability/2026-12-17/admission-final.md#local-and-metric-freshness)
with `Local` admission, adaptive scraping reduced **scrape response bytes by 9.2%**
compared with fixed 250 ms polling. Mean sample age at dispatch rose from
157.1 ms to 195.6 ms. The more time workers spend under pressure, the closer
the polling rate gets to the fixed baseline.

Run the [admission benchmark](benchmarking.md#per-pod-admission) with the defaults,
then repeat the same workload with all three intervals set to `250`. Compare
[`scrape_bytes`, `sample_age` and `wait`](opentelemetry.md#http-admission)
alongside worker CPU usage and network traffic before choosing intervals.

### Regular autoscaling scrapes

`MetricsScrapingWorker` follows `SlimFaas:MetricsScraping:ScrapeIntervalMilliseconds`
(5 s in the shipped configuration) unless a function overrides it. The leader
uses the following process for regular pod scrapes.

1. It discovers pods that:
    - are part of your SlimFaas workloads, and
    - expose Prometheus-compatible HTTP metrics via annotations.

2. For each pod that has Prometheus HTTP annotations (for example):

    - `prometheus.io/scrape: "true"`
    - `prometheus.io/scheme: "http"` (optional, defaults to HTTP)
    - `prometheus.io/port: "5000"` (optional)
    - `prometheus.io/path: "/metrics"` (optional)

   the worker builds the target URL:

   ```text
   <scheme>://<pod-ip>:<port><path>
   ```

3. It sends a **single HTTP GET** to each due metrics endpoint and
   parses the standard Prometheus exposition format:

   ```text
   <metric_name>{optional_labels} <value> [optional_timestamp]
   ```

4. For each parsed metric line, it decides whether to store the sample
   in the in-memory `IMetricsStore` (see next section).

Only this lightweight HTTP metrics scrape happens at the configured cadence; no other
“debug” or control endpoints are called on your functions during scraping.

Targets are fetched with bounded parallelism (`SlimFaas:MetricsScraping:MaxConcurrentTargets`,
default `8`). `ScaleConfig.ScrapeIntervalMilliseconds` can accelerate one function
without forcing every function in the cluster to use the same cadence.

SlimFaas exposes the scaler state through `slimfaas_autoscaler_trigger_value`,
`slimfaas_autoscaler_trigger_valid`, `slimfaas_autoscaler_current_replicas`,
`slimfaas_autoscaler_desired_replicas`, `slimfaas_autoscaler_ready_replicas` and
`slimfaas_autoscaler_last_decision`. Scrape health is available through
`slimfaas_metrics_scrape_duration_seconds`, `slimfaas_metrics_scrape_failures_total`
and `slimfaas_metrics_scrape_last_success_unixtime`. Queries are never used as labels.

---

### Requested metric keys only

To keep memory and I/O usage small, SlimFaas does **not** store every metric
it sees. Instead, it maintains a dynamic allow-list of **requested metric names**
via `IRequestedMetricsRegistry`.

A metric name becomes “requested” in two situations:

1. It appears in a `SlimFaas/Scale.Triggers[].Query` used by the AutoScaler.
2. It is referenced at least once in a call to the debug endpoint
   [`POST /debug/promql/eval`](#debug-http-endpoints).

During scraping:

- For each metric line, SlimFaas:
    - extracts the metric name (e.g. `http_server_requests_seconds_count`,
      `slimfaas_function_queue_ready_items`, etc.),
    - checks if this name is present in the requested set,
    - **only stores the sample if the metric name is requested**.

All other metrics are simply ignored.

#### Enabling new metrics via debug

If you run a debug query that uses a metric which was **not** previously requested,
for example:

```bash
curl -X POST "http://localhost:5000/debug/promql/eval"   -H "Content-Type: application/json"   -d '{
    "query": "max_over_time(some_new_metric{function=\"fibonacci\"}[30s])"
  }'
```

then:

- `IRequestedMetricsRegistry` will add `some_new_metric` to the requested set,
- from the next scraping cycles onward, the scraper will start storing
  samples for `some_new_metric` (provided the pods actually expose it).

This is not retroactive: data is only available from the moment the metric
becomes requested.

---

### Scraping node, master node, and database synchronization

The leader handles both scraping and scaling decisions. Adding gateways therefore
does not multiply the number of scrapes against each worker. The leader updates
the in-memory `IMetricsStore` and periodically saves a snapshot under `metrics:store`.
Followers load the snapshot for local queries. Admission samples travel separately
and retain their original collection time.

---

### Retention window (30 minutes)

The in-memory `IMetricsStore` is a time-bucketed structure, keyed by Unix timestamps
in seconds. On each scrape:

- new samples are added under the **current timestamp bucket**,
- older buckets that fall outside the retention window are removed.

By default, SlimFaas keeps **only 30 minutes of data** in the store.
Instant selectors ignore a series after it has missed **three configured scrape intervals**.
Explicit range selectors such as `[1m]` use their own window.

Practical implications:

- PromQL range windows like `[15s]`, `[30s]`, `[1m]`, `[5m]`, `[15m]` work as expected.
- Longer windows (e.g. `[1h]`, `[6h]`) effectively see only the **most recent
  30 minutes** of samples and may produce misleading results.
- The autoscaler and debug endpoints always work on “recent” data, which keeps
  memory usage predictable and bounded.

When combined with the requested-metrics filter, this retention model gives you
a compact, autoscaling-oriented time series store: just enough history to compute
rates, quantiles and queue peaks, without trying to be a full Prometheus
replacement.

---

### HTTP demand

With `Sync.Mode` set to `Local` or `Strict`, or with `Async.UseMetrics` enabled,
SlimFaas adds an `http_demand` trigger. It works even if you omit `SlimFaas/Scale`.
The trigger uses the existing admission samples and gateway reports.

Suppose a pod has a configured ceiling of ten requests. It reports four slots,
four calls are running and three are waiting. **The default mode requests a
second replica** when the shortage persists for two scaling passes. If a
second worker already has three free slots, the waiting calls fit.

| `SlimFaas/Scale` field | HTTP replica recommendation |
| --- | --- |
| `"HttpDemand":"Auto"` (default) | Use observed limits for waiting work on paths that use admission metrics. Use the static calculation at zero, without applicable metrics or without waiting work. |
| `"HttpDemand":"Static"` | Keep the previous `ceil((waiting + executing) / NumberParallelRequestPerPod)` calculation. In the example this gives one replica. |
| `"HttpDemand":"Disabled"` | Omit the built-in HTTP trigger. Explicit triggers, activity wake-up, dependency handling and protection for active calls remain in effect. |

For example, set `SlimFaas/Scale: '{"HttpDemand":"Static","ReplicaMax":8}'`
to keep the previous HTTP calculation and limit scaling to eight replicas.

In `Auto`, a ready worker contributes its reported total capped by
`NumberParallelRequestPerPod`. A closed rule contributes zero on the path it
protects. The leader applies the concurrency budget in the same scope as
admission.

- In `Strict` mode, the leader uses the same committed reservations as routing.
  Running queue attempts, durable stream deliveries and unresolved transports
  occupy slots. A gateway's report of a running call does not charge its
  reservation a second time. When the function budget is full, adding a pod
  cannot admit another call.
- In `Local` mode, each gateway has its own synchronous budget. The leader
  takes the largest additional replica count needed by any gateway or by the
  durable queue. For example, two gateways can each run five calls on a pod
  reporting five slots. With a limit of ten per gateway, one more waiting
  call can still request a second pod.

For a sustained deficit, the leader divides the missing slots by the mean
positive worker limit and rounds up. If all workers are blocked, it tries one
extra replica. The leader starts from the original replica count and includes
an added pod in the baseline for the next increase once that pod reports a
positive limit for the waiting work. The slots can already be in use.

For example, if the first pod drops from four slots to two and a second pod
starts serving two requests, the baseline increases to two even though the
total stays at four. If the second pod stays closed, changes in the first
pod's limit alone cannot raise the baseline. A burst ending resets the
two-pass confirmation but preserves this safeguard. When a rule blocks only
synchronous requests, a successful queue delivery cannot reopen that path.
Strict admission with identical rules shares one probe across both paths.

During startup, incomplete gateway reports or missing, expired or invalid
required samples, the capacity calculation holds the current replica count.
Other triggers can still increase it. The largest recommendation goes through
the usual replica bounds, policies and stabilization. Inspect `http_demand` in
`POST /debug/scaling/simulate`. Its `Value` is total demand, `Threshold` is the
static per-pod ceiling, and `Detail` shows the eligible slots, occupancy and
waiting work. A confirmed shortage also shows the baseline and capacity target.
Previews do not count as scaling passes. Both decisions use the same frozen
observations. Setting `CurrentReplicas` to zero previews the static wake-up
calculation. If a positive override differs from the observed ready count,
the HTTP trigger holds the simulated replica count.

### Admission and demand

The leader uses function demand and individual pod readings to set the
[adaptive scraping](#adaptive-scraping) interval.

For modes selecting a sync pod, gateways report disjoint waiting and executing counts. Ready and running durable work comes from the shared queue once. The worker moves each committed reservation from waiting to executing before fetching the body or visiting another function. This protects the serving replica from scale-down during a slow dispatch. Delayed retries enter demand when eligible. Pending requests remain visible even if every pod is blocked. Running streams protect active work during scale-down.

When a pod and a named scaling source share a metrics URL, one fetch can serve both consumers. Each keeps its own history, timeout and eligibility state. A late response can update a slower local or external scaler while the admission sample expires. Each history stores only its selected metric families, including every matching label set. A named external debug query extends only that source. A change of leader term or scheduling mode invalidates outstanding reads and their errors. For fixed and adaptive scrapes, the series limit applies to the union of metric families requested on that target. Unrelated triggers on other URLs do not consume the limit. An invalid family affects only consumers that require it. This lets a sleeping function wake from a metric exposed by another function.

A gateway finishes each set of demand changes in pages of up to 128 functions before collecting the next set. The sample cursor advances independently of periodic demand resets. The gateway reads demand as it sends each page. The leader checks freshness from the start of the scan, including the final page’s transit time. If the scan reaches three seconds, scale-down waits for a fresh update. A restarted gateway whose clock moved backwards can replace the old session with a fresh reset after the three-second peer lifetime. The leader rejects delayed frames from displaced sessions.

Each scaling pass reads peer demand, activity and the completeness of paged reports together after the scaler providers finish. The leader blocks scale-down while a report is incomplete or the reporting gateways differ from the current deployment inventory. When a gateway name is reused with a new pod UID, the leader requires a reset from that UID and rejects delayed reports from the old pod. A terminating gateway blocks reductions until it leaves the inventory, even if its last report expires. If discovery refreshes during provider evaluation, the scaler reads demand from the latest inventory. Readiness changes on another function preserve external wake-ups even when the orchestrator shares a resource version. The scaler checks the effective scrape interval and sample age again at decision time. Losing leadership invalidates the entire pass, including after re-election. Changes to a function's provider inputs discard the earlier results and suppress reductions for that function during the pass. A late scale response cannot overwrite it. Accepted increases driven by HTTP demand count against the scale-up policy period even when the function has no explicit trigger. Waking a sleeping function keeps the existing exemption.

## Debug HTTP endpoints

SlimFaas exposes two **debug HTTP endpoints** to help you understand:

- Which metrics are actually stored in the in-memory metrics store,
- How your PromQL expressions are evaluated by the internal PromQL mini-evaluator.

> These endpoints are designed for **local development, QA, and troubleshooting**.
> In production, you should restrict access to them (authN/authZ, network policies, etc.)
> or expose them only to operators.

---

### `POST /debug/promql/eval`

Evaluate a PromQL expression **against the current in-memory metrics store** and see
the scalar value that the AutoScaler would use.

This endpoint also:

- Enables PromQL-driven scraping via `IMetricsScrapingGuard` (so the scraping worker
  will actively collect metrics referenced in queries),
- Registers the metric names found in the query via `IRequestedMetricsRegistry`
  (so the scraper can focus on relevant metrics).

#### Request

- Method: `POST`
- Path: `/debug/promql/eval`
- Body (JSON, `PromQlRequest`):

```jsonc
{
  "query": "max_over_time(slimfaas_function_queue_ready_items{function=\"fibonacci\"}[30s])",
  "nowUnixSeconds": 1732100000,
  "deployment": "fibonacci"
}
```

Fields:

- `query` (required): the PromQL expression to evaluate.
- `nowUnixSeconds` (optional): Unix timestamp (seconds) to use as “now” for range selectors.
  If omitted, the evaluator uses the **latest timestamp available in the store**.
- `deployment` (optional): restricts evaluation to series scraped from this deployment.
  Autoscaler evaluations always apply this isolation automatically.

#### Successful response (200)

Body (JSON, `PromQlResponse`):

```json
{
  "value": 42.0
}
```

This is the final scalar value returned by the PromQL mini-evaluator.

#### Example: evaluate queue length over 30 seconds

```bash
curl -X POST "http://localhost:5000/debug/promql/eval"   -H "Content-Type: application/json"   -d '{
    "query": "max_over_time(slimfaas_function_queue_ready_items{function=\"fibonacci\"}[30s])"
  }'
```

Possible response:

```json
{
  "value": 128
}
```

#### Example: evaluate RPS

```bash
curl -X POST "http://localhost:5000/debug/promql/eval"   -H "Content-Type: application/json"   -d '{
    "query": "sum(rate(http_server_requests_seconds_count{namespace=\"default\",job=\"fibonacci\"}[1m]))"
  }'
```

Possible response:

```json
{
  "value": 17.352941176470587
}
```

You can compare this value with the trigger `Threshold` to understand
how the AutoScaler will compute `desiredReplicas`.

#### Error responses

The endpoint returns structured errors when something goes wrong.

**1. Missing or empty query**

```bash
curl -X POST "http://localhost:5000/debug/promql/eval"   -H "Content-Type: application/json"   -d '{"query": ""}'
```

Response (400):

```json
{
  "error": "query is required"
}
```

**2. Parse error / unsupported syntax**

```json
{
  "error": "Unexpected trailing characters in query"
}
```

**3. Result is NaN or Infinity**

For example, when there is no data or a division by zero:

```json
{
  "error": "PromQL result is NaN or Infinity (probably no data or division by zero)."
}
```

**4. Internal error**

Unexpected exceptions during evaluation are returned as RFC 7807 problem details:

```json
{
  "type": "about:blank",
  "title": "Evaluation error",
  "status": 500,
  "detail": "Some internal exception message..."
}
```

Use this endpoint to **dry-run** any PromQL expression before using it
in `SlimFaas/Scale.Triggers[].Query`.

---

### `GET /debug/store`

Inspect a **summary of the in-memory metrics store** and see which metric names are
currently being “requested” by the autoscaler and by your debug PromQL calls.

This endpoint does *not* dump all the raw samples. Instead, it returns a compact view
of what’s inside the store.

#### Request

- Method: `GET`
- Path: `/debug/store`
- Body: none

#### Response (200)

Body (JSON, `MetricsStoreDebugResponse`):

```json
{
  "requestedMetricNames": [
    "http_server_requests_seconds_count",
    "slimfaas_function_queue_ready_items"
  ],
  "timestampBuckets": 48,
  "seriesCount": 1262,
  "totalPoints": 1262
}
```

Fields:

- `requestedMetricNames`
  List of distinct metric names registered via `IRequestedMetricsRegistry`, typically from:
    - `SlimFaas/Scale.Triggers[].Query` (autoscaler triggers),
    - calls to `POST /debug/promql/eval`.

  If this list is empty, it usually means that no PromQL-based queries
  have been registered yet, and the scraper may not be focusing on any metric.

- `timestampBuckets`
  Number of distinct timestamps currently stored. This is roughly the size
  of the internal rolling window in “buckets”.

- `seriesCount`
  Number of time series (deployment × pod × metric key) in the store.

- `totalPoints`
  Total number of points `(timestamp, series)` currently stored.

#### Example: inspect the metrics store

```bash
curl "http://localhost:5000/debug/store"
```

Example response:

```json
{
  "requestedMetricNames": [
    "http_server_requests_seconds_count",
    "slimfaas_function_queue_ready_items"
  ],
  "timestampBuckets": 4,
  "seriesCount": 8,
  "totalPoints": 8
}
```

How to read this:

- Your PromQL queries currently reference two metric names
  (HTTP request counter and queue length gauge).
- The store holds data for 4 different timestamps.
- There are 8 logical series (e.g. 2 metrics × 4 pods).
- Each series has one point per timestamp, so `totalPoints = 8`.

If `timestampBuckets` stays at `0` or `1` for a long time, it usually means that:

- the scraping worker is not running,
- or it cannot reach your pods (annotations, network, etc.).

Using this endpoint together with `POST /debug/promql/eval` gives you a very quick way
to understand “what SlimFaas sees” when making autoscaling decisions.

---

## Decision algorithm details

The following describes the legacy path, retained for configurations without external wake-up.
See [external metrics](#external-metrics-and-opt-in-wake-up) for the additive path.

```text
for each function:

  1. Read current replicas and configuration (annotations).

  2. Compute "last activity" timestamp using:
     - HTTP history,
     - schedule wake-up times,
     - dependency activity.

  3. HTTP/schedule-based 0→N / N→0 system:

     - If inactivity is longer than the current timeout:
         proposedReplicas = MinIdleReplicas

     - Else if replicas < MinActiveReplicas and dependencies are ready:
         proposedReplicas = MinActiveReplicas

     - Else:
         proposedReplicas = currentReplicas

  4. Prometheus-based N→M system:

     - If there is a SlimFaas/Scale annotation with at least one trigger
       AND currentReplicas > 0:

         desiredFromMetrics = AutoScaler(proposedReplicas, metrics...)

         - If MinIdleReplicas == 0 AND proposedReplicas == 0:
             - If desiredFromMetrics <= 0:
                 desiredReplicas = 0   (both systems agree on scale-to-zero)
             - Else:
                 desiredReplicas = max(1, desiredFromMetrics) (metrics veto scale-to-zero)
           Else:
             desiredReplicas = desiredFromMetrics

       Else:
         desiredReplicas = proposedReplicas

  5. If desiredReplicas != currentReplicas:
       call Kubernetes Scale (Deployment replicas) for this function.
```

Key points:

- HTTP/schedule wake-up is preserved. External signals are evaluated before dependency ordering so dependencies can start first.
- Existing configurations evaluate metrics only if `currentReplicas > 0`; `ScaleFromZero: true` additionally evaluates external triggers at zero.
- When `MinIdleReplicas = 0` and a `SlimFaas/Scale` configuration has at least one trigger, **scale-to-zero requires both subsystems to agree**:
    - HTTP/schedule must declare the function idle enough to go down to 0,
    - metrics must also say that `desiredReplicas <= 0`.
      If metrics still require capacity (`desiredReplicas > 0`), SlimFaas keeps at least one replica alive (`max(1, desiredFromMetrics)`).
- The final decision is applied only if `desiredReplicas` differs from the current value.

---

## Configuration examples

### 1. Simple RPS-based autoscaling with scale-to-zero

This example:

- Scales based on **requests per second (RPS)**,
- Allows **scale-to-zero** after 5 minutes of inactivity,
- Starts with 1 pod when waking up.

```yaml
apiVersion: apps/v1
kind: Deployment
metadata:
  name: fibonacci
  namespace: default
  annotations:
    SlimFaas/MinIdleReplicas: "0"
    SlimFaas/MinActiveReplicas: "1"
    SlimFaas/TimeoutSecondBeforeSetReplicasMin: "300"
    SlimFaas/Scale: >
      {
        "ReplicaMax": 10,
        "Triggers": [
          {
            "MetricType": "AverageValue",
            "MetricName": "rps_per_pod",
            "Query": "sum(rate(http_server_requests_seconds_count{namespace=\"${namespace}\",job=\"${app}\"}[1m]))",
            "Threshold": 20
          }
        ]
      }
spec:
  replicas: 1
  # ...
```

Interpretation:

- Target: **20 RPS per pod**.
- Scale-up/down formula:

  ```text
  desiredReplicas = ceil(currentRps / 20)
  ```

- After 5 minutes with no activity (HTTP or schedule), the HTTP/schedule system **proposes** scaling the function down to 0.
  If no `SlimFaas/Scale` trigger is configured, SlimFaas will scale to 0.
  If at least one trigger is configured, SlimFaas will actually scale to 0 **only if metrics also allow `desiredReplicas <= 0`**; otherwise it will keep at least one replica (or more, according to the metrics).

### 2. Combined trigger: RPS per pod + queue length

This example:

- Uses two triggers:
    - RPS per pod,
    - Total queue length for this function.
- Uses per-pod and total constraints.

```yaml
apiVersion: apps/v1
kind: Deployment
metadata:
  name: my-queue-driven-func
  namespace: default
  annotations:
    SlimFaas/MinIdleReplicas: "1"
    SlimFaas/MinActiveReplicas: "2"
    SlimFaas/TimeoutSecondBeforeSetReplicasMin: "600"
    SlimFaas/Scale: >
      {
        "ReplicaMax": 50,
        "Triggers": [
          {
            "MetricType": "AverageValue",
            "MetricName": "rps_per_pod",
            "Query": "sum(rate(http_server_requests_seconds_count{namespace=\"${namespace}\",job=\"${app}\"}[1m]))",
            "Threshold": 30
          },
          {
            "MetricType": "Value",
            "MetricName": "queue_length",
            "Query": "sum(slimfaas_function_queue_ready_items{function=\"${app}\"})",
            "Threshold": 200
          }
        ],
        "Behavior": {
          "ScaleUp": {
            "StabilizationWindowSeconds": 0,
            "Policies": [
              { "Type": "Percent", "Value": 100, "PeriodSeconds": 15 },
              { "Type": "Pods",    "Value": 10,  "PeriodSeconds": 15 }
            ]
          },
          "ScaleDown": {
            "StabilizationWindowSeconds": 300,
            "Policies": [
              { "Type": "Percent", "Value": 50, "PeriodSeconds": 30 }
            ]
          }
        }
      }
spec:
  replicas: 2
  # ...
```

Behavior:

- For each trigger, the AutoScaler computes a desired replica count.
- The final `desiredReplicas` is the **maximum** of:
    - the desired from RPS trigger,
    - the desired from queue length trigger.

### 3. Business-hours warmup via Schedule

The [business-hours manifest](functions.md#8-scheduling-function-wake-up-and-scale-down)
wakes the function at 08:00 Paris time, raises its active minimum to three at
09:00, and allows it to scale to zero after an hour of evening inactivity.

---

## Best practices

1. **Always set a meaningful `ReplicaMax`**
   Avoid unbounded scaling in case of incorrect thresholds or noisy metrics.

2. **Choose `MinIdleReplicas` carefully**
    - Use `0` only when you accept cold start latency.
    - Use `1` or more for critical, low-latency functions.

3. **Use reasonable PromQL windows**
    - Prefer metrics such as `rate(...[1m])` or `rate(...[5m])` rather than raw counters.
    - Avoid overly short windows that create noisy signals.

4. **Be conservative with scale-down**
    - Add a `ScaleDown` stabilization window.
    - Use smaller percent values (e.g., 50%) to avoid aggressive shrink.

5. **Use an independent exporter for metric-driven wake-up**
    - Function-local metrics disappear when the function stops.
    - An external exporter must stay available at zero worker replicas.
    - Enable `ScaleFromZero: true` explicitly. Keep HTTP/schedule wake-up for existing workloads.

6. **Document each trigger**
    - Use `MetricName` for clear semantic names.
    - Keep the PromQL queries in team documentation or dashboards.

7. **Align replica bounds with any HorizontalPodAutoscaler**
    - Keep `MinActiveReplicas` lower than or equal to the HPA `minReplicas`, and set `MinIdleReplicas` to `0` or to `minReplicas`.
    - Do not add `SlimFaas/Scale` triggers to a Deployment targeted by an HPA.
    - See [Using SlimFaas with a Kubernetes HorizontalPodAutoscaler](#using-slimfaas-with-a-kubernetes-horizontalpodautoscaler).

---

## Observability & debugging

To understand and debug autoscaling behavior:

1. **Logs from ReplicasService / ScaleReplicasWorker**
    - Debug logs show time left before scale-down.
    - Info logs show scaling decisions:

      ```text
      Scale up {Deployment} from {Current} to {Desired}
      Scale down {Deployment} from {Current} to {ReplicasMin}
      ```

2. **Logs from the AutoScaler / PromQL evaluator**
    - Warnings when:
        - PromQL queries fail,
        - Metric values are NaN or infinite,
        - Thresholds are invalid.

3. **Prometheus / Grafana dashboards**
    - Visualize:
        - The PromQL used in triggers.
        - The effective RPS, queue length, etc.
        - The number of replicas per function over time.

4. **Debug HTTP endpoints**
    - Use `/debug/promql/eval` to validate PromQL expressions against the current store.
    - Use `/debug/store` to check that metrics are being scraped and stored.

5. **Metrics for desired vs actual replicas**
    - Expose or log the desired replica count computed per tick for better visibility.

---

## FAQ

### Q1. Why does my AutoScaler not wake a function from zero?

Existing configurations deliberately preserve HTTP/schedule wake-up. To enable external
wake-up, declare `Sources`, reference a source from a trigger, and set `ScaleFromZero: true`.
Check source availability, a positive metric, dependency readiness and scale-up policies.
A policy containing only percentages permits no increase from zero; include a `Pods` policy.
Local metrics never wake a function using old observations left in the store.

---

### Q2. What happens if all triggers return invalid metrics?

If all triggers in `SlimFaas/Scale` produce invalid values (NaN, Inf, negative, PromQL error):

- The AutoScaler ignores them.
- The replica count is left unchanged, except for:
    - enforcing `MinIdleReplicas`,
    - enforcing `ReplicaMax`.

---

### Q3. How do I enable scale-to-zero?

Set:

```yaml
annotations:
  SlimFaas/MinIdleReplicas: "0"
  SlimFaas/TimeoutSecondBeforeSetReplicasMin: "300"
```

After 300 seconds of inactivity (considering HTTP history, schedule, and dependencies), the HTTP/schedule system will **propose** scaling the function down to 0.

- If there is no `SlimFaas/Scale` trigger for this function, SlimFaas will scale the function down to 0.
- If there is at least one `SlimFaas/Scale` trigger, SlimFaas will only scale to 0 if the metrics-based AutoScaler also computes `desiredReplicas <= 0`. Otherwise, it will keep at least one replica running until metrics also consider that 0 is safe.

---

### Q4. How do I temporarily disable the Prometheus AutoScaler for a function?

Simply remove the `SlimFaas/Scale` annotation from the Deployment (or set it to an empty config with no triggers):

```yaml
annotations:
  SlimFaas/Scale: >
    {
      "Triggers": []
    }
```

With no valid triggers, the `N → M` system will effectively be disabled; only `0 → N` / `N → 0` will remain active.

---

### Q5. Can I combine several triggers for one function?

Yes.

- Each trigger computes its own desired replica count.
- The AutoScaler chooses the **maximum** of all trigger outputs.
- This lets you, for example, scale based on:
    - both RPS and queue length,
    - or RPS and CPU usage, etc.


## External metrics and opt-in wake-up

`SlimFaas/Scale` accepts named HTTP/HTTPS Prometheus/OpenMetrics exposition endpoints.
SlimFaas scrapes these URLs itself and runs its existing PromQL subset locally; the URL is
not a Prometheus `/api/v1/query` endpoint. No Redis/Kafka-specific integration is required.

Add these annotations under **`spec.template.metadata.annotations`** in Kubernetes,
or `functions.<name>.annotations` in native local mode:

```yaml
SlimFaas/MinIdleReplicas: "0"
SlimFaas/MinActiveReplicas: "1"
SlimFaas/TimeoutSecondBeforeSetReplicasMin: "300"
SlimFaas/Scale: |
  {
    "ReplicaMax": 20,
    "ScaleFromZero": true,
    "ScrapeIntervalMilliseconds": 5000,
    "Sources": [
      {"Name": "jobs", "Url": "http://jobs-exporter.default.svc.cluster.local:9090/metrics"}
    ],
    "Triggers": [
      {
        "Source": "jobs",
        "MetricType": "AverageValue",
        "MetricName": "pending_jobs",
        "Query": "sum(jobs_pending{queue=\"emails\"})",
        "Threshold": 10
      }
    ],
    "Behavior": {
      "ScaleUp": {
        "StabilizationWindowSeconds": 0,
        "Policies": [{"Type": "Pods", "Value": 20, "PeriodSeconds": 15}]
      },
      "ScaleDown": {
        "StabilizationWindowSeconds": 300,
        "Policies": [{"Type": "Percent", "Value": 100, "PeriodSeconds": 15}]
      }
    }
  }
```

`jobs_pending` is an example gauge, not a metric guaranteed by every exporter. It should
explicitly emit zero when there is no work. With `jobs_pending{queue="emails"} 73`, the
raw target is `ceil(73 / 10) = 8`. The example allows `0 → 8` immediately; the default
scale-up policies instead allow at most four pods on the initial step.

| Field | Default | Meaning |
|---|---|---|
| `Sources` | Empty | Sources owned by this function |
| `Sources[].Name` | Required | Unique, nonblank name, at most 128 characters, no control characters |
| `Sources[].Url` | Required | Absolute HTTP/HTTPS exposition URL, without embedded credentials or fragment |
| `Triggers[].Source` | Absent | Historical local scope, including existing built-in SlimFaas queue gauges |
| `ScaleFromZero` | `false` | Permit active external triggers to wake a zero-replica function |

Source cadence inherits the function's `ScrapeIntervalMilliseconds`, then the global
setting. Multiple triggers referencing one source share its scrape. The exporter must
remain running independently of the scaled function. Existing `prometheus.io/*` pod
annotations are unnecessary for external-only scaling and retain their original meaning.

To mix sources, add ordinary triggers without `Source` alongside external triggers.
Each external trigger sees only its named source; local triggers retain their historical
scope. Equal metric names, labels or exporter URLs do not merge sources across functions
or namespaces. Changing an URL starts a new source history. Formulas remain:

```text
AverageValue: ceil(metricValue / Threshold)
Value:        ceil(max(currentReplicas, 1) * metricValue / Threshold)
```

The engine takes the maximum valid recommendation, then applies limits, policies and
stabilization. At zero, only external triggers participate in metric wake-up; missing
local metrics are expected and do not prevent it. `MinActiveReplicas` continues to govern
HTTP/schedule wake-up and is not an intermediate step for a metric-only wake-up. If both
request capacity, the HTTP request remains respected, within `ReplicaMax` for the new
wake-up path. Dependencies wake first, without synthesizing HTTP requests or consuming
the worker's scale-up policy while it waits. Infrastructure/quota protection still applies.

Returning to zero requires HTTP/schedule inactivity and a zero metric recommendation
after stabilization. External activity does not reset the HTTP inactivity clock. When
`PodScaledUpByDefaultWhenInfrastructureHasNeverCalled` is enabled, its existing initial
keep-warm behavior also remains in effect.

### External-source failures

A failed scrape immediately invalidates that source's previous observations. A missing
selector in the latest scrape, a malformed selected sample, a nonfinite result or data
at least three effective scrape intervals old is invalid, including for range queries.
Missing data is never replaced by zero. Any invalid trigger blocks metric-driven
scale-down, while another valid trigger may still scale up, subject to replica limits.
Unknown source names, duplicate definitions and unsupported URLs become `Misconfigured`
triggers instead of silently disabling the complete Scale configuration.

Only the leader scrapes. On startup or leadership change, persisted history is retained
but external source health requires a new successful scrape. The existing streaming size,
line, selected-series, concurrency and timeout limits also apply to external URLs. There
are no immediate retries beyond the next scheduled cycle. A scrape that cannot fit completely
in the bounded store is rejected atomically, preventing a partial sum from removing capacity.
HTTPS uses normal certificate
validation; authentication is outside this feature.

### Debugging and rollout

Add `source` together with `deployment` to the existing debug endpoint. Query the
leader's direct HTTP port for external sources; followers have no trusted source health
until they become leader and successfully scrape. The URL below assumes port 30023 is the leader:

```bash
curl -X POST http://127.0.0.1:30023/debug/promql/eval \
  -H 'Content-Type: application/json' \
  -d '{"deployment":"worker","source":"jobs","query":"sum(jobs_pending{queue=\"emails\"})"}'
```

An unknown source or unusable observation returns HTTP 400 with a diagnostic. Requests
without `source` keep their existing scope and do not include external series.
See [observability](opentelemetry.md#external-autoscaling-sources) for source metrics.

1. Upgrade all SlimFaas instances with existing annotations first.
2. Add sources and triggers to a pilot function with `ScaleFromZero: false`.
3. Check source health and scaling while replicas are already running.
4. Set `ScaleFromZero: true` to enable external wake-up.

For rollback, restore the previous annotations **before** restoring the older image.
Turning off `ScaleFromZero` alone is insufficient: older images do not understand `Source`
and cannot apply its isolation. Do not activate new annotations during a mixed-version rollout.

Run the [controllable exporter demo](https://github.com/SlimPlanet/SlimFaas/tree/main/demo/external-autoscaling)
with `slimfaas.local.external-metrics.yaml`, or its Kubernetes manifests.


## Explain and preview a decision

The dashboard’s **Views → Scaling** view exposes the actual decision stages, trigger/source health, recent changes and application outcome. Its playground evaluates alternative thresholds, queries and policies against an isolated copy of the current context, including stabilization history. It does not affect collection, histories or capacity. See [Scaling diagnostics and playground](user-interface.md#scaling-diagnostics-and-playground) for examples and limits, and the [simulation API](api-reference.md#scaling-simulation-request).

## Using SlimFaas with a Kubernetes HorizontalPodAutoscaler

SlimFaas can share a function with a Kubernetes `HorizontalPodAutoscaler` (HPA): SlimFaas
puts the function to sleep and wakes it up (`N → 0` and `0 → N`), and the HPA adjusts the
running replicas, for example from CPU usage (`N → M`).

Both write the same field, the `replicas` of the Deployment or StatefulSet `scale`
subresource, and neither knows about the other. Their bounds must therefore agree,
otherwise one of them undoes the other's changes at every cycle.

### How the two controllers interact

For a function without `SlimFaas/Scale` triggers:

- **While the function is active**, SlimFaas keeps the replica count chosen by the HPA,
  as long as it meets the current `MinActiveReplicas`. When it falls below that minimum and dependencies are ready, SlimFaas restores it.
- **After `TimeoutSecondBeforeSetReplicasMin` seconds of inactivity**, SlimFaas sets the
  replicas to `MinIdleReplicas`, whatever the HPA chose. Inactivity is measured from the
  requests that go through SlimFaas, the schedule and the activity of the functions that
  depend on it, not from CPU usage.
- **At zero replicas**, the HPA stops scaling its target as long as its `minReplicas` is
  greater than `0`. This is standard Kubernetes behavior, so SlimFaas scale-to-zero keeps working.
- **On wake-up**, SlimFaas scales the function to `MinActiveReplicas`. The HPA resumes and
  brings the count within `[minReplicas, maxReplicas]`.

### Configuration rules

- **Keep `MinActiveReplicas` lower than or equal to the HPA `minReplicas`.** After a
  wake-up, the HPA raises a lower count to `minReplicas` and scales it from there. A scheduled active minimum above the HPA minimum can cause the two controllers to repeatedly reverse each other’s changes.
- **Set `MinIdleReplicas` to `0` or to the HPA `minReplicas`.**
    - With `0`, SlimFaas scales the idle function to zero and the HPA pauses.
    - A positive value lower than `minReplicas` makes SlimFaas scale an idle function down
      to `MinIdleReplicas` at every cycle while the HPA scales it back up to `minReplicas`.
    - An idle minimum above the HPA minimum can likewise cause conflicting writes during inactivity.
- **Do not configure `SlimFaas/Scale` triggers on a function targeted by an HPA.** Both are
  `N → M` autoscalers and would compete for the replica count. Use either the HPA or the
  [SlimFaas Prometheus AutoScaler](#configuring-n--m-scale-prometheus-autoscaler) for a given function.
- **Route the function's traffic through SlimFaas**, or declare a `SlimFaas/Schedule`. Traffic
  that reaches the pods directly does not count as activity: SlimFaas scales the function
  down to `MinIdleReplicas` after the timeout even if the HPA has scaled it up under this load.

### HPA example

The function wakes up with 2 replicas, the HPA scales it between 2 and 8 replicas while it
is active, and SlimFaas scales it to zero after 5 minutes without requests:

```yaml
apiVersion: apps/v1
kind: Deployment
metadata:
  name: receiver
spec:
  selector:
    matchLabels:
      app: receiver
  template:
    metadata:
      labels:
        app: receiver
      annotations:
        SlimFaas/Function: "true"
        SlimFaas/NumberParallelRequest: "2"
        SlimFaas/MinIdleReplicas: "0"                         # 0 or the HPA minReplicas
        SlimFaas/MinActiveReplicas: "2"                     # <= the HPA minReplicas
        SlimFaas/TimeoutSecondBeforeSetReplicasMin: "300"
    spec:
      containers:
        - name: receiver
          image: my-registry/receiver:latest
          resources:
            requests:
              cpu: 100m                                   # required by the CPU utilization target
---
apiVersion: autoscaling/v2
kind: HorizontalPodAutoscaler
metadata:
  name: receiver
spec:
  scaleTargetRef:
    apiVersion: apps/v1
    kind: Deployment
    name: receiver
  minReplicas: 2                                          # >= SlimFaas/MinActiveReplicas
  maxReplicas: 8
  metrics:
    - type: Resource
      resource:
        name: cpu
        target:
          type: Utilization
          averageUtilization: 65
```

The Deployment leaves `spec.replicas` out, as Kubernetes recommends for any HPA target:
re-applying the manifest then keeps the replica count chosen by SlimFaas or the HPA.
While the function is asleep, `kubectl describe hpa receiver` reports the `ScalingActive`
condition as `False` with the reason `ScalingDisabled`. The HPA resumes as soon as SlimFaas
wakes the function up.
