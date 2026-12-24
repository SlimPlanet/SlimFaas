<div align="center">
  <img src="docs/SlimFaas.png" alt="SlimFaas" />
</div>

# SlimFaas

**Route by pod capacity. Scale idle apps to zero.**

SlimFaas is an open source HTTP gateway and autoscaler for Kubernetes.
The first request wakes an idle workload. SlimFaas can use each pod’s reported
capacity to decide [where to send the next request](docs/functions.md#which-pod-gets-the-next-request)
and [when to add another pod](docs/autoscaling.md#http-demand).

[Try it locally](docs/get-started-local.md) · [Deploy on Kubernetes](docs/get-started-kubernetes.md) · [Watch the penguin send six HTTP requests (45 s)](https://slimfaas.dev/films/penguin.html) · [Documentation](https://slimfaas.dev)

In the animation, the first request wakes two pods. After the second request,
pod A uses its only slot and pod B uses one of two. [Adaptive scraping](docs/autoscaling.md#configure-the-intervals)
checks A every 250 ms and B every second. SlimFaas detects A’s new second slot
with the Prometheus query `max(application_max_concurrency)`.

With `Strict` admission, the next two requests fill the free slots on A and B.
Two more callers wait through two scaling passes. With `HttpDemand` set to
`Auto`, SlimFaas requests a third pod, which handles both calls. All six
callers get a reply. After the idle timeout, the app returns to zero pods.

<div align="center">

[![Live Stream dashboard showing a cold start, queued work and two kinds of message delivery](docs/media/live-stream/preview.gif)](https://slimfaas.dev/#live-stream-dashboard)

[Watch the narrated video (MP4)](docs/media/live-stream/dashboard.mp4) · [English transcript](docs/media/live-stream/transcript.txt) · [Reproduce the recording](demo/live-stream-video)

### Start exploring

Choose [Kubernetes](docs/get-started-kubernetes.md), [native local processes](docs/get-started-local.md), or [Docker Compose](docs/get-started-docker-compose.md). Open the built-in dashboard and follow the [Guided Tour](docs/guided-tour.md) with cURL or the [Bruno collection](demo/bruno-slimfaas-demo). Find all runtime routes in the [API Reference](docs/api-reference.md).

Source builds and the .NET client require **.NET SDK 11.0.101 or a newer stable .NET 11 SDK**. Frontend builds use **Node 26 LTS** and **pnpm 12.29.0** where applicable. The NuGet client now targets `net11.0` only; see [client compatibility](docs/clients.md#runtime-compatibility).

The [precompiled local demo](docs/get-started-local.md) packages the dashboard, functions and jobs without requiring a .NET or Node installation. It requires a release containing the new `SlimFaas-Local-*` bundles; source-based development remains available in [Local Mode](docs/native-local-mode.md).

## CNCF Sandbox project

SlimFaas is a [Cloud Native Computing Foundation Sandbox project](https://www.cncf.io/projects/slimfaas/).

<img alt="CNCF logo" src="https://www.cncf.io/wp-content/uploads/2022/07/cncf-stacked-color-bg.svg" width="220"/>

[Join us on CNCF Slack](https://cloud-native.slack.com/archives/C08CRC77VDE) · [Community Meeting Calendar](https://calendar.google.com/calendar/embed?src=be1dd72d18650490580a7d5d96a45a6eebe0fc4c9fe8adce630754cbb6121cca%40group.calendar.google.com&ctz=Europe%2FParis) · [Code of Conduct](https://github.com/cncf/foundation/blob/main/code-of-conduct.md)

</div>

[![Continuous Integration](https://github.com/SlimPlanet/SlimFaas/actions/workflows/main.yml/badge.svg)](https://github.com/SlimPlanet/SlimFaas/actions/workflows/main.yml)
[![Quality Gate](https://sonarcloud.io/api/project_badges/measure?project=SlimPlanet_SlimFaas&metric=alert_status)](https://sonarcloud.io/dashboard?id=SlimPlanet_SlimFaas)
[![Reliability](https://sonarcloud.io/api/project_badges/measure?project=SlimPlanet_SlimFaas&metric=reliability_rating)](https://sonarcloud.io/component_measures?id=SlimPlanet_SlimFaas&metric=reliability_rating)
[![Security](https://sonarcloud.io/api/project_badges/measure?project=SlimPlanet_SlimFaas&metric=security_rating)](https://sonarcloud.io/component_measures?id=SlimPlanet_SlimFaas&metric=security_rating)
[![Code Coverage](https://sonarcloud.io/api/project_badges/measure?project=SlimPlanet_SlimFaas&metric=coverage)](https://sonarcloud.io/component_measures?id=SlimPlanet_SlimFaas&metric=Coverage)
[![Docker SlimFaas](https://img.shields.io/docker/pulls/axaguildev/slimfaas.svg?label=docker+pull+slimfaas)](https://hub.docker.com/r/axaguildev/slimfaas/builds)
[![Docker Image Size](https://img.shields.io/docker/image-size/axaguildev/slimfaas?label=image+size+slimfaas)](https://hub.docker.com/r/axaguildev/slimfaas/builds)
[![Docker Image Version](https://img.shields.io/docker/v/axaguildev/slimfaas?sort=semver&label=latest+version+slimfaas)](https://hub.docker.com/r/axaguildev/slimfaas/builds)
[![Artifact Hub](https://img.shields.io/endpoint?url=https://artifacthub.io/badge/repository/slimfaas)](https://artifacthub.io/packages/search?repo=slimfaas)
[![FOSSA Status](https://app.fossa.com/api/projects/git%2Bgithub.com%2FSlimPlanet%2FSlimFaas.svg?type=shield&issueType=license)](https://app.fossa.com/projects/git%2Bgithub.com%2FSlimPlanet%2FSlimFaas?ref=badge_shield&issueType=license)
[![FOSSA Status](https://app.fossa.com/api/projects/git%2Bgithub.com%2FSlimPlanet%2FSlimFaas.svg?type=shield&issueType=security)](https://app.fossa.com/projects/git%2Bgithub.com%2FSlimPlanet%2FSlimFaas?ref=badge_shield&issueType=security)
[![OpenSSF Scorecard](https://api.scorecard.dev/projects/github.com/SlimPlanet/SlimFaas/badge)](https://scorecard.dev/viewer/?uri=github.com/SlimPlanet/SlimFaas)
[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/10016/badge)](https://www.bestpractices.dev/projects/10016)

SlimFaas is a lightweight, plug-and-play Function-as-a-Service (FaaS) platform for Kubernetes, native local processes, Docker Compose and Podman Compose.
It’s designed to be **fast**, **simple**, and **extremely slim** — with a very opinionated, **autoscaling-first** design:
- `0 → N` wake-up from HTTP history & schedules,
- `0 → N` wake-up from **Kafka lag** via the companion **SlimFaas Kafka** service,
- `N → M` scaling powered by PromQL, plus opt-in `0 → N` wake-up from independent OpenMetrics exporters,
- internal metrics store, debug endpoints, and scale-to-zero out of the box.
- built-in **User Interface** at the SlimFaas root address to see functions, jobs, nearby queues, Streams, and real-time messages, including Data API journeys and store counts/volumes.
- **[Scaling diagnostics and playground](docs/user-interface.md#scaling-diagnostics-and-playground)** to explain live decisions and preview changes without modifying production.
- temporary **Data Files** endpoints to ingest and stage binaries (from tiny to very large) with TTL-friendly storage — perfect for caching & agentic workflows.
- temporary **Data Sets** endpoints (`/data/sets`) to store small, Redis-like KV payloads (cache, JSON state, flags) with optional TTL — replicated through the cluster via a robust consensus layer.
- opt-in **[Dead Letter Queues](docs/async-functions.md#dead-letter-queues)** to retain terminal async failures, inspect original payloads, and requeue safely through private-by-default APIs and an optional dashboard page.


---

## Why Use SlimFaas?

### Make the most of each pod

Choose a Prometheus metric that reflects your workload's bottleneck. SlimFaas
evaluates your PromQL expression separately for each pod. You can set a dynamic
concurrency limit, pause new requests at a threshold, or combine both.

For example, an HTTP service can report how many requests each worker can
handle at once. If a pod reports two slots and both are busy, SlimFaas can
send a new call to another pod with a free slot. When a busy pod reports
more capacity, the proxy can use it for the next call. Requests already
in progress stay on their original pods.

[Configure routing with your own metrics](docs/functions.md#per-pod-admission) · [Tune adaptive scraping](docs/autoscaling.md#configure-the-intervals)

### 🚀 Autoscaling that actually understands your traffic

- **Scale-to-zero & wake-up**
    - Scale down to `0` after inactivity with configurable timeouts.
    - Wake up from `0 → N` based on real HTTP traffic and/or cron-like schedules.
    - Wake up from `0 → N` based on **Kafka topic activity**, using **SlimFaas Kafka** to monitor consumer lag and call the SlimFaas wake-up API.
    - Set `MinActiveReplicas` and `MinIdleReplicas` to control capacity during traffic and after inactivity.

- **Two-phase scaling model**
    - **`0 → N`**: driven by HTTP history, schedules, **and Kafka lag (SlimFaas Kafka)** to bring functions online only when they’re needed.
    - **`N → M`**: driven by a built-in PromQL mini-evaluator on top of an internal metrics store.
    - Existing local-metric configurations run while pods exist; independent external sources can opt into wake-up with `ScaleFromZero: true`.

- **PromQL-driven autoscaler**
    - Express scaling rules with PromQL-style queries, for example:
        - `sum(rate(http_server_requests_seconds_count{namespace="...",job="..."}[1m]))`
        - `max_over_time(slimfaas_function_queue_ready_items{function="my-func"}[30s])`
        - `histogram_quantile(0.95, sum by (le) ( rate(http_server_requests_seconds_bucket{...}[1m]) ))`
    - Choose whether thresholds are **per pod** (`AverageValue`) or **global** (`Value`).
    - Configure scale-up/scale-down policies and stabilization windows inspired by HPA/KEDA.

- **Integrated metrics scraping**
    - By default, adaptive scraping checks a pod under pressure every 250 ms, active pods every second and idle pods every 5 seconds.
    - SlimFaas scrapes annotated pod endpoints and explicitly configured external HTTP/HTTPS OpenMetrics sources.
    - The leader can use one HTTP request when admission and autoscaling checks are due on the same URL. The autoscaler stores only the metrics requested by triggers or debug queries.

- **Debug-friendly**
    - `POST /debug/promql/eval` – evaluate a PromQL expression against the internal store and see the scalar result.
    - `GET /debug/store` – inspect what metrics are being scraped, how many series exist, and retention size.
    - Designed so you can easily answer: *“What does SlimFaas see when it decides to scale?”*

- **FinOps-minded**
    - 30-minute metrics retention window for predictable memory usage.
    - Native scale-to-zero and schedules to keep non-critical workloads cold when they’re not needed.
    - Slim control-plane footprint to avoid burning resources in your autoscaling logic itself.

### 🧵 Synchronous and Asynchronous Functions

- [Per-pod admission](docs/functions.md#per-pod-admission) lets HTTP requests and SSE streams wait for capacity and share a limit with queued work. Try the [seven-slot example](docs/guided-tour.md#share-seven-worker-slots).
- [HTTP/2 proxying](docs/functions.md#http-versions-and-streaming) uses HTTP/2 by default for the Fibonacci demo. SlimFaas detects cleartext HTTP/2 support once per function on each node, falls back to HTTP/1.1 for older servers and multiplexes SSE streams.
- Simple HTTP endpoints for both **sync** and **async** calls.
- Async mode:
    - Limit the number of concurrent requests per function.
    - Configure retry behaviors and backoff strategies.
    - Drive autoscaling decisions from queue metrics.

### ⏱ Jobs

- Run **one-off**, **batch**, and **scheduled (cron)** jobs via HTTP calls.
- Configure:
    - concurrency,
    - visibility (public/private),
    - retry behavior.

### 🔐 Private/Public Functions and Jobs

Mark functions as **public** or **private**. The Kubernetes demo installs standard NetworkPolicies for the private listener and the private function pods. Its optional Ingress serves public function calls. See [Security](docs/security.md) for pod-to-pod authentication and [the Kubernetes guide](docs/get-started-kubernetes.md#isolate-public-and-private-function-calls) for the listener configuration.

### 📣 Publish/Subscribe Internal Events

- Synchronously send events to **every replica** of selected functions.
- No additional event bus required — ideal for cluster-local fan-out, cache invalidation, configuration refresh, etc.

### 🧰 Data Files & Data Sets (real-time ingestion + ephemeral caching + robust KV)

SlimFaas includes two complementary “data” APIs:

#### 📁 Data Files (temporary binary artifacts)

**Data Files** endpoints are designed to **stream, store, and serve temporary files** — from tiny payloads to *very large* binaries.
Ideal for **agentic workflows** and **real-time ingestion**: upload once, get an `id`, then let tools/functions consume it when they’re ready.

- Stream-first uploads (without buffering in memory or disk)
- **Agentic-ready** attachments & multi-step flows
- **Ephemeral caching** for intermediate artifacts
- **TTL-based** lifecycle (auto-expiration)

#### 🧠 Data Sets (Redis-like KV for small state)

**Data Sets** endpoints provide a **small, Redis-like KV store** (raw bytes) replicated across the SlimFaas cluster.

- Stream-first uploads
- Store **anything small**: JSON, strings, flags, lightweight cache entries
- Optional `ttl` in **milliseconds** (auto-expiration)
- Hard limit: **1 MiB per value**

### 🧠 “Mind Changer” (Status & Wake-up API)

- Built-in REST APIs to:
    - monitor function and replica status,
    - wake functions up on demand,
    - integrate autoscaling state into your own tools/dashboards.

### 🔌 Plug and Play

- Deploy SlimFaas as a standard pod/StatefulSet with minimal configuration.
- Onboard existing workloads simply by adding annotations:
    - let SlimFaas manage their scaling without rewriting your applications.

### ⚡ Slim & Fast

- Written in .NET with:
    - focus on performance and low memory footprint,
    - AOT-friendly design,
    - minimal dependency surface.

---

## Ready to Get Started?

Check out:

- [Get Started](docs/get-started.md) – Choose Kubernetes, native local processes or Docker Compose.
- [Local Mode](docs/native-local-mode.md) – Run functions, Jobs, development processes, and a supervised SlimFaas cluster directly on your machine.
- Scaling
    - [Autoscaling](docs/autoscaling.md) – Configure `0 → N` / `N → M` autoscaling, PromQL triggers, metrics scraping, and debug endpoints.
    - [Kafka Connector](docs/kafka.md) – Use Kafka topic lag to wake functions and keep workers alive while messages are flowing.
    - [Planet Saver](docs/planet-saver.md) – Start and monitor replicas from a JavaScript frontend.
- Functions & Workloads
    - [Functions](docs/functions.md) – Call functions synchronously or asynchronously.
    - [User Interface](docs/user-interface.md) – Monitor functions, queues, jobs, and real-time messages.
    - [Clients](docs/clients.md) – Integrate SlimFaas with .NET and Python applications.
    - [Events](docs/events.md) – Use internal publish/subscribe events.
    - [Streams](docs/streams.md) - Durable events and retained history. Each HTTP or WebSocket subscription can deliver to one replica, accept the first success or wait for all ready replicas. Try the [broadcast demo](docs/guided-tour.md#broadcast-to-two-ready-replicas).
    - [Jobs](docs/jobs.md) – Define, schedule, and run one-off jobs.
    - [OpenTelemetry](docs/opentelemetry.md) – Enable distributed tracing, metrics, and logs.
    - [Benchmarks](docs/benchmarking.md) – Measure sync/async, data, Files, Streams, Jobs and WebSocket throughput, CPU/RAM, latency and native-local scaling; export campaign tables offline.
- Data & Files
    - [Data Files](docs/data-files.md) – Ingest, store, and serve temporary binary artifacts.
    - [Data Sets](docs/data-sets.md) – Store replicated, Redis-like key-value payloads with optional TTL.
- [How It Works](docs/how-it-works.md) – Understand SlimFaas architecture and request flows.

### Technical references

- [Local three-node orchestrator](docs/local-orchestrator.md)
- [Memory profiling](docs/memory-profiling.md)
- [ZLinq JIT and Native AOT measurements on Apple M4 Pro](docs/performance-benchmarks-m4.md)
- [Unified SlimData mutation batching](docs/slimdata-unified-batching.md)
- [SlimData batch modes](docs/slimdata-batch-modes.md)
- [Environment-variable breaking changes](docs/BREAKING_CHANGES_ENVIRONMENT_VARIABLES.md)
- [Dependency management policy](docs/dependency-management.md)
- [Security policy](SECURITY.md)

We hope SlimFaas helps you **simplify autoscaling**, **reduce costs**, and **keep your serverless workloads slim**.

---

### Community & Governance

- **Community Meeting**
  Join us through our [Community Meeting Calendar](https://calendar.google.com/calendar/embed?src=be1dd72d18650490580a7d5d96a45a6eebe0fc4c9fe8adce630754cbb6121cca%40group.calendar.google.com&ctz=Europe%2FParis)
    - [ICS file](https://calendar.google.com/calendar/ical/be1dd72d18650490580a7d5d96a45a6eebe0fc4c9fe8adce630754cbb6121cca%40group.calendar.google.com/public/basic.ics)

- **Slack Channel**
  Join our channel on the [CNCF Slack](https://cloud-native.slack.com/archives/C08CRC77VDE) to connect with other SlimFaas users.

- **Code of Conduct**
  SlimFaas follows the [CNCF Code of Conduct](https://github.com/cncf/foundation/blob/main/code-of-conduct.md).

Enjoy SlimFaas!

## Software Bill of Materials (SBOM)

The [release process](docs/releasing.md) coordinates a common version across native archives, local demo bundles, Docker images, npm, NuGet and Python. Maintainers approve a stable release by merging the automatically prepared release PR; alpha/beta publication is explicit.

After activation of the new pipeline, releases include per-artifact and per-image-platform SPDX and CycloneDX SBOMs, resolved dependency evidence (including native AOT and embedded web interfaces), SHA-256 checksums, Sigstore signatures and build provenance. The [release guide](docs/releasing.md#verification-for-consumers) describes verification and recovery. Historical releases are unchanged.

The [dependency management policy](docs/dependency-management.md) describes dependency selection and updates; the [security policy](SECURITY.md) explains vulnerability reporting.

---

## Adopters

List of organizations using this project in production or at stages of testing.

<div align="center">
  <img src="docs/adopters_logo/AXA.png" alt="AXA" />
</div>

---

Add your logo via a pull request:

- Logo must be in PNG format, 100 px wide and 100 px high.
- Add your logo to the `docs/adopters_logo` folder.

### Live operational dashboard

The embedded [SlimFaas dashboard](docs/user-interface.md) opens on a full-window live traffic map. Select a function to inspect replicas and scaling, a queue to inspect backlog and dead letters, or a Stream to browse history and subscribers. Set and Files open their metadata inventories. Wake a sleeping workload directly on the map, or use **Wake all functions** in the header.


### External metrics autoscaling

Scale running functions from independent Prometheus/OpenMetrics exporters and optionally
wake them from zero with `SlimFaas/Scale.ScaleFromZero: true`. Existing annotations keep
their behavior. See [configuration and rollout](docs/autoscaling.md#external-metrics-and-opt-in-wake-up)
and the [native/Kubernetes exporter demo](demo/external-autoscaling/README.md).
