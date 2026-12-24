# Route by pod capacity. Scale idle apps to zero.

SlimFaas is an HTTP proxy and autoscaler for Kubernetes. It can use each pod’s Prometheus metrics to [route HTTP requests](functions.md#per-pod-admission) and [decide when to add a pod](autoscaling.md#http-demand).

[**Try SlimFaas locally**](get-started-local.md) · [Watch the penguin send six HTTP requests (45 s)](https://slimfaas.dev/films/penguin.html) · [View on GitHub](https://github.com/SlimPlanet/SlimFaas)

In the animation, each lit window represents a running pod. The first request wakes two pods. After the second request, each pod handles one call. Only pod A is full, so [adaptive scraping](autoscaling.md#configure-the-intervals) checks A four times as often as B.

> **Pod A** · 1/1 slots used · Checked every 250 ms
>
> **Pod B** · 1/2 slots used · Checked every 1 s

**Pod A reports a second slot.** SlimFaas detects the change with `max(application_max_concurrency)`. In `Strict` mode it reserves one slot per request, filling A and B before adding a pod.

Two more callers wait through two scaling passes. With `HttpDemand` set to `Auto`, SlimFaas requests pod C, which serves both callers. The fourth window stays dark. All six callers get a reply. After the idle timeout, the app returns to zero pods.

- [**Local processes**](get-started-local.md)
  Run native processes without Docker or Kubernetes.
- [**Kubernetes**](get-started-kubernetes.md)
  Run SlimFaas alongside your HTTP workloads.
- [**Docker Compose**](get-started-docker-compose.md)
  Start the demo in containers on your machine.

## Live Stream dashboard

Watch a real Kubernetes deployment wake up, process 30 queued requests on four pods and return to zero.

[![Live dashboard preview showing autoscaling and message delivery](media/live-stream/preview.gif)](media/live-stream/dashboard.mp4)

[Full demo (3 min 11 s)](media/live-stream/dashboard.mp4) · [Transcript](media/live-stream/transcript.txt) · [Quick overview (39 s)](media/live-stream/marketing.mp4)

Jump to [the first HTTP request](media/live-stream/dashboard.mp4#t=21), [queue-based scaling](media/live-stream/dashboard.mp4#t=52.7) or [two ways to deliver an event](media/live-stream/dashboard.mp4#t=88.6).

**From eight windows to Versailles** · What if each window were a pod? Watch the house light up as traffic grows. The costs in this animation are illustrative.

[English film (1 min 52 s)](https://raw.githubusercontent.com/SlimPlanet/SlimFaas/04440e17b051cd6a24db79331e2d691735c65638/docs/media/live-stream/house.mp4) · [Film en français (2 min 08 s)](https://raw.githubusercontent.com/SlimPlanet/SlimFaas/04440e17b051cd6a24db79331e2d691735c65638/docs/media/live-stream/house-fr.mp4)

## CNCF & Community

![CNCF logo](https://www.cncf.io/wp-content/uploads/2022/07/cncf-stacked-color-bg.svg)

SlimFaas is a [CNCF Sandbox project](https://www.cncf.io/projects/slimfaas/). Meet the community, ask questions and help shape the project.

- [CNCF Landscape](https://landscape.cncf.io)
- [CNCF Slack](https://cloud-native.slack.com/archives/C08CRC77VDE)
- [Community Meeting Calendar](https://calendar.google.com/calendar/embed?src=be1dd72d18650490580a7d5d96a45a6eebe0fc4c9fe8adce630754cbb6121cca%40group.calendar.google.com&ctz=Europe%2FParis)
- [Subscribe to the calendar (ICS)](https://calendar.google.com/calendar/ical/be1dd72d18650490580a7d5d96a45a6eebe0fc4c9fe8adce630754cbb6121cca%40group.calendar.google.com/public/basic.ics)
- [Code of Conduct](https://github.com/cncf/foundation/blob/main/code-of-conduct.md)
- [Contribute to SlimFaas](../CONTRIBUTING.md)

## See your requests move

Open the built-in dashboard, send a request and watch the target function wake. Follow asynchronous work through a queue, observe job executions, and inspect replicas as they start and stop.

The [Guided Tour](guided-tour.md) takes you through the core features with copyable cURL commands and an executable Bruno collection. Each step explains the expected result and what to look for in the UI.

## Build with the features you need

| Your application needs to… | Start with |
|---|---|
| Call an HTTP service and wait for its response | [Synchronous functions](functions.md) |
| Accept work now and process it later | [Asynchronous functions and callbacks](functions.md#2-asynchronous-functions) |
| Notify ready subscribers | [Events](events.md) |
| Execute a task once or on a schedule | [Jobs](jobs.md) |
| Store small state, counters or temporary artifacts | [Data Sets](data-sets.md) and [Data Files](data-files.md) |
| Reduce idle replicas or scale out under load | [Autoscaling](autoscaling.md) |
| Route requests by queue depth or available concurrency | [Per-pod admission](functions.md#per-pod-admission) |
| Connect a worker over WebSocket | [Official clients](clients.md) |
| Wake consumers from Kafka lag | [Kafka connector](kafka.md) |
| Show a wake-up experience in a frontend | [Planet Saver](planet-saver.md) |

## Understand and operate SlimFaas

SlimFaas is an HTTP proxy with orchestration workers and a replicated SlimData store. It can manage Kubernetes workloads, Docker containers or native local processes. The deployment model changes; application routes stay familiar.

Read [How It Works](how-it-works.md), look up a route in the [API Reference](api-reference.md), configure the [dashboard](user-interface.md), or export telemetry with [OpenTelemetry](opentelemetry.md). For measured performance and reproducible commands, use [Benchmarks](benchmarking.md).

## Open source, built together

SlimFaas was originally created by AXA France. Contributions, reproducible bug reports and documentation improvements are welcome.

- [Source and issues](https://github.com/SlimPlanet/SlimFaas)
- [Contributing](../CONTRIBUTING.md)
- [Releases](https://github.com/SlimPlanet/SlimFaas/releases)
