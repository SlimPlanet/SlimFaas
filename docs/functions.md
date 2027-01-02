# SlimFaas Functions

SlimFaas supports synchronous and asynchronous HTTP calls. This page covers
synchronous invocation and shared function configuration. See
[Asynchronous Functions](async-functions.md) for durable queues, retries,
callbacks and Dead Letter Queues.

---

## Follow an invocation

For a synchronous call, the caller keeps its connection open while SlimFaas waits for a ready replica and proxies the response. A wake-up can therefore be visible before the first successful response.

```mermaid
sequenceDiagram
    participant Caller
    participant Gateway as SlimFaas proxy
    participant Orchestrator
    participant Function as HTTP function
    Caller->>Gateway: /function/name/path
    opt No ready replica
        Gateway->>Orchestrator: Request wake-up
        Orchestrator->>Function: Start replicas and check readiness
    end
    Gateway->>Function: Forward HTTP request
    Function-->>Gateway: Status, headers and response body
    Gateway-->>Caller: Stream the response
```

An asynchronous call separates durable acceptance from execution. See the
[async architecture](async-functions.md#architecture-and-lifecycle), follow the
[Guided Tour](guided-tour.md#4-queue-work-retry-and-complete-callbacks), then
[scale out with an async burst](guided-tour.md#scale-from-n-to-m-with-an-async-backlog).

## 1. Synchronous Functions

Synchronous calls block until the underlying function pod handles the request and returns a response.

- **Route**:
  `GET/POST/PUT/... http://<slimfaas>/function/<functionName>/<path>`

- **Example**:
  GET http://localhost:30021/function/fibonacci1/hello/guillaume → 200 (OK) with response from fibonacci1

If your function has scaled to zero, SlimFaas automatically **wakes it up** and waits until at least one replica is ready (subject to internal timeouts).

---

## 2. Asynchronous Functions

Calls to `/async-function/{functionName}/{path}` return **202 Accepted after
durable enqueueing**, not after execution. The dedicated
[Asynchronous Functions](async-functions.md) page explains concurrency, retries,
deferred callbacks, and [DLQ capture and replay](async-functions.md#dead-letter-queues).

---

### Async body storage threshold

`SlimFaas:AsyncBodyOffloadThresholdBytes` controls where an async body is stored.
At the default of **1,048,576 bytes (1 MiB)**, bodies up to and including 1 MiB
stay in the queue entry. Bodies of **1,048,577 bytes** or more use
[Files](data-files.md). The same boundary applies with `Content-Length` and
chunked requests, including the root function route. The threshold must be
positive and smaller than `Array.MaxLength`. The HTTP request size limit is
configured separately through `Kestrel:Limits:MaxRequestBodySize`.

To set the recommended threshold explicitly, use this environment variable on
each SlimFaas instance.

```yaml
env:
  - name: SlimFaas__AsyncBodyOffloadThresholdBytes
    value: "1048576"
```

Lowering the threshold moves more bodies out of Raft payloads and adds Files
storage and transfer work. WAL geometry and the 64 KiB queue-decoder boundary
are independent of this threshold. Existing queued entries keep their stored
representation and follow their queue's retry policy. Both macOS campaigns
found higher throughput for some large bodies at 512 KiB. The overall
comparisons missed the guardrails. Keep 1 MiB for general workloads. See the
[initial campaign](reliability/2026-11-18/supervisor-repair-benchmarks.md#comparisons)
and [repeat](reliability/2026-11-18/benchmark-repetition.md#comparisons).

## 3. Wake Function

You can explicitly “wake up” a function without invoking a specific route:

- **Route**:
  `POST http://<slimfaas>/wake-function/<functionName>`

- **Response**:
  `204 (No Content)`

This is handy if you want to ensure the function is running before real traffic arrives.

---

## 4. Listing Functions

SlimFaas exposes a route to check the readiness status of all registered functions:

- **Route**:
  `GET http://<slimfaas>/status-functions`

- **Response**:
  An array of objects with details like `NumberReady`, `NumberRequested`, `PodType`, `Visibility`, etc.

```json
[
    {
      "NumberReady": 1,
      "NumberRequested": 1,
      "PodType": "Deployment",
      "Visibility": "Public",
      "Name": "fibonacci1"
    }
]
```

## 5. Private vs. Public Functions

Functions default to **Public**. To make a Kubernetes Deployment or StatefulSet private, set `SlimFaas/DefaultVisibility` to `Private` on its pod template. Use `SlimFaas/PathsStartWithVisibility` to make exceptions for specific path prefixes. For example, the public listener can serve paths beginning with `/health` on this private function.

```yaml
spec:
  template:
    metadata:
      annotations:
        SlimFaas/Function: "true"
        SlimFaas/DefaultVisibility: "Private"
        SlimFaas/PathsStartWithVisibility: "Public:/health"
```

With separate function listeners, the public port returns `403` for private paths and the private port accepts both visibilities. SlimFaas uses the local TCP port for that decision. The cluster network controls which pods can reach each listener. The receiving application authenticates callers and authorizes operations. See [Security](security.md).

`SlimFaas/PathsStartWithVisibility` rules are evaluated in their declared order. The first matching path prefix determines visibility; matching ignores case and an optional leading `/`. Rules that do not match are skipped silently. If no rule matches, the configured function visibility applies.

The `Public:` and `Private:` prefixes are parsed when the configuration is loaded. In status responses, each rule therefore has separate `Path` and `Visibility` fields; the prefix is not part of `Path`. Event subscription visibility is configured separately through [`SlimFaas/SubscribeEvents`](events.md#1-subscribe-to-events).

In single-listener mode, an **Untrusted** function will be considered as outside the namespace and will not be able to access Private actions.  By default, a function is **Trusted**.

```yaml
metadata:
    annotations:
        SlimFaas/DefaultTrust: "Trusted" # Trusted or Untrusted
```

### How callers are classified

In the default single-listener setup, a call is **internal** when the source address of its TCP connection is the address of a Trusted function pod or of a job pod. The comparison is exact (`10.0.0.1` never matches `10.0.0.10` or `110.0.0.1`), and IPv4-mapped IPv6 addresses compare equal to their IPv4 form.

The `X-Forwarded-For` header is **ignored by default**: a caller cannot become internal by forging it. If a reverse proxy sits between the callers and SlimFaas and must pass the original client address, declare it in `SlimFaas:TrustedProxies` (IP addresses or CIDR networks). SlimFaas then honours **one hop** of `X-Forwarded-For`, and only for connections coming from those proxies:

```yaml
env:
  - name: SlimFaas__TrustedProxies__0
    value: "10.0.0.5"          # a reverse proxy with a fixed address
  - name: SlimFaas__TrustedProxies__1
    value: "10.250.1.0/28"     # a subnet reserved for the ingress controller only
```

> **Warning.** `TrustedProxies` controls **authorization**, not just request attribution: every address in the list may declare any client address and therefore reach Private functions and peer endpoints on behalf of a Trusted pod. Declare only addresses owned exclusively by the proxy: its fixed IP, or a subnet that contains nothing but proxy instances. Never declare the whole pod CIDR (for example `10.244.0.0/16` on a common cluster network) or any subnet in which ordinary workloads can be scheduled; doing so reopens the header spoofing this check prevents.

Source addresses remain a weak identity: sidecars share the pod address, and a call that reaches a function pod without going through SlimFaas is not checked by SlimFaas. Use a NetworkPolicy to restrict the function ports to SlimFaas when that matters.

## 6. Function Configuration

You can configure the synchronous HTTP timeout and the retry policies used by asynchronous and publish calls with `SlimFaas/Configuration`:

```json
{
  "DefaultSync": {
    "HttpTimeout": 120
  },
  "DefaultAsync": {
    "HttpTimeout": 120,
    "TimeoutRetries": [2,4,8],
    "HttpStatusRetries": [500,502,503,504]
  },
  "DefaultPublish": {
    "HttpTimeout": 120,
    "TimeoutRetries": [2,4,8],
    "HttpStatusRetries": [500,502,503,504]
  }
}
```

Synchronous calls make exactly one HTTP request and never retry. `DefaultSync` therefore supports only `HttpTimeout`.
Connections from SlimFaas to function pods are recycled after five minutes when the current request finishes.
This connection lifetime is independent of `HttpTimeout` and does not retry failed requests.
Pod selection uses the latest published destination cache, including when the
request captured its function configuration earlier. Connection recycling and
destination-cache updates address separate parts of routing.
With direct pod routing, observing a Kubernetes deletion timestamp removes that
pod from new ready-target selections even if its readiness conditions still say
true during graceful termination. Already active requests retain their configured
timeouts. If Kubernetes discovery is unavailable, SlimFaas retains its last known
snapshot until synchronization succeeds again.

`TimeoutRetries` defines the delays in seconds between attempts for asynchronous and publish calls. `HttpStatusRetries` lists the HTTP statuses that trigger those retries.

The default retry statuses include `504`. An expired worker reservation or a
WebSocket delivery timeout can produce that status without the function having
received the message. Explicit status lists remain authoritative: include `504`
when those failures should use the bounded retry budget. Enable the
[DLQ](dead-letter-queues.md) to retain terminal failures after that budget.
Queue entries keep their acceptance-time policy; upgrading does not change old
entries or reconstruct messages already evicted under a previous policy.

Every section is optional. When a section or property is omitted, SlimFaas applies its defaults. For example, the following configuration customizes only publish calls; sync and async keep their default 120-second timeout, and async keeps its default retry policy:

```json
{
  "DefaultPublish": {
    "HttpTimeout": 15,
    "TimeoutRetries": [1,2,4],
    "HttpStatusRetries": [500,502,503]
  }
}
```

### Per-pod admission

**Decide which pods can take the next request using your own Prometheus metrics.**
A Ready pod may have a full worker pool. SlimFaas evaluates instant PromQL
expressions against each pod's own `/metrics` response, so a busy pod can finish
its work while other replicas keep accepting calls.

| What the worker reports | How to use it |
| --- | --- |
| Total requests it can run concurrently | Set `Shared.MaxConcurrencyQuery` to `max(application_max_concurrency)`. Each pod can advertise a different limit and change it over time. |
| A resource approaching saturation | Use `Shared.Rules` to pause and resume new work based on a gauge such as `max(worker_queue_depth)` or [KV cache usage](guided-tour.md#route-streaming-inference-by-kv-cache-pressure). |

Use either mechanism or combine them. The example below applies both to HTTP
requests, SSE streams and queued HTTP deliveries. Replace the gauge names with
metrics your workers expose and set the scrape port accordingly. On Kubernetes,
place this `metadata` block under the workload's `spec.template`. Omit
`SlimFaas/Admission` to keep existing routing and queue behavior.

```yaml
metadata:
  annotations:
    SlimFaas/Function: "true"
    SlimFaas/NumberParallelRequest: "100"
    SlimFaas/NumberParallelRequestPerPod: "10"
    prometheus.io/scrape: "true"
    prometheus.io/path: "/metrics"
    prometheus.io/port: "8080"
    SlimFaas/Admission: |
      {
        "Shared": {
          "MaxConcurrencyQuery": "max(application_max_concurrency)",
          "Rules": [{"Query":"max(worker_queue_depth)","StopAt":5,"ResumeAt":1}],
          "ScrapeMs": {"Idle":5000,"Active":1000,"Pressure":250}
        },
        "Sync": {"Mode":"Strict","MaxPendingPerGateway":128,"MaxWaitSeconds":120},
        "Async": {"UseMetrics":true}
      }
```

#### Which pod gets the next request?

Suppose five requests arrive together and three ready pods report these values
with the configuration above.

| Pod | In flight | Reported limit | Queue depth | New requests it can take |
| --- | ---: | ---: | ---: | --- |
| A | 2 | 2 | 0 | 0 · All slots are in use |
| B | 3 | 8 | 1 | **5** · The rule is open and five slots are free |
| C | 1 | 10 | 5 | 0 · The queue has reached `StopAt` |

**Pod B gets the next request**, even though it already has the most calls in
flight. If the reported limits and queue depths hold, it can take all five
additional requests. Pod C keeps its existing call and can take new ones
once its queue falls to `ResumeAt` (1) or below.

For synchronous calls in `Local` and `Strict`, each gateway looks for the
eligible pod with the fewest active calls it tracks. It starts just after the
last pod selected, skipping ineligible pods. With equal loads, A, B and C
take turns. If B pauses, A and C alternate until B reopens.

An earlier candidate also ties the first least-busy pod when both use exactly
the same fraction of their effective limits. At 1/2 and 2/4 the pods now take
turns, where counting calls alone used to favor 1/2. At 1/2 and 2/8 the pod
with one call still wins. The effective limit is the smaller of the configured
cap and the reported capacity when enabled.

In `Strict` mode each selection still requires a reservation against the shared
pod and function limits. If every pod is full, synchronous calls can wait
within the configured limits and queued deliveries stay queued.

[Adaptive scraping](autoscaling.md#adaptive-scraping) lets the leader detect
when capacity returns. With the defaults above, it checks a pod under pressure
every 250 ms. When calls wait for the function, it checks all its ready pods
at that rate.

#### Choose how gateways share capacity

| Sync.Mode | HTTP and SSE | Async when UseMetrics is false (default) |
| --- | --- | --- |
| `Default` (default) | Wait for readiness and use the existing least-connections proxy | Existing queue limits |
| `Local` | Apply rules and capacity at each gateway independently. Several gateways may exceed the cap together. | Existing queue limits |
| `Strict` | Reserve one function and pod slot atomically in SlimData | Share static and dynamic limits, skip rules |

In `Strict`, SlimData can apply adjacent claims and releases for the same function in one committed batch. Each operation keeps its own validation and result. A gateway reserves only the slot needed for the current request. A lower capacity pauses new work until enough slots become available. Batching needs no configuration.

When strict requests compete for capacity, each gateway gives its oldest waiting requests priority. The function limit (`NumberParallelRequest`) bounds the group that can try for a slot at once. Cancelling a request removes it from the group. Requests can still complete out of order and gateways do not enforce a global arrival order.

Set `Async.UseMetrics` to `true` in any mode to apply both the rules and the capacity query to [durable HTTP delivery](async-functions.md#retry-and-concurrency). Pod selection needs directly addressable replicas. For Kubernetes keep `{pod_ip}` in the function URL. With a service URL, SlimFaas logs the name of each function that requires pod selection and excludes it from routing. Discovery continues for other functions. For static limits alone omit `Shared` and the scrape annotations. For example, `SlimFaas/Admission: '{"Sync":{"Mode":"Strict"}}'` needs no admission scrapes.

To reuse a scaling expression, give the local trigger a unique `MetricName`
and reference it in the admission rule. This example adapts the [inference demo](guided-tour.md#route-streaming-inference-by-kv-cache-pressure).
Add both annotations alongside the worker's scrape settings.

```yaml
SlimFaas/Scale: |
  {"Triggers":[{"MetricName":"kv","Query":"max(demo_kv_cache_blocks)","Threshold":75}]}
SlimFaas/Admission: |
  {
    "Sync":{"Mode":"Strict"},
    "Shared":{"Rules":[{"ScaleMetric":"kv","StopAt":80,"ResumeAt":30}]}
  }
```

Choose either `Query` or `ScaleMetric` in each rule. The name is case-sensitive
and must identify one local trigger on the same function. A named external
source or a range query cannot serve as a pod reading. Scaling evaluates the
expression across the function on its regular schedule. Admission evaluates
it per pod with independent thresholds and adaptive intervals. Upgrade all
gateways before deploying the new reference syntax.

Use instant PromQL expressions over a single scrape of one pod, for example `max(worker_queue_depth)`. Range selectors such as `[30s]` are rejected. Use the existing autoscaler history for time windows. After a change of leader, pod identity or rule, a new evaluator keeps the rule closed until it observes a value at or below `ResumeAt`.

The capacity gauge reports a nonnegative integer **total**. With five busy slots, a report of seven allows two more admissions. A report of twelve is capped at ten. A drop to four or zero pauses new calls while existing work continues. Each rule closes at or above `StopAt`, reopens at or below `ResumeAt` and keeps its state in between. All required rules must allow dispatch. Missing, invalid or expired required data blocks that pod. A sample expires two scrape intervals after collection. Gateways discard samples produced with a previous capacity query, rule set or scrape interval. A change to the metrics URL immediately invalidates the old capacity on the leader and followers, even when the pod UID stays the same. Admission waits for a valid sample from the new URL.

A non-finite or malformed selected series invalidates its metric family for admission. Examples include an unquoted label value such as `depth{worker=b} 9` and duplicate label names such as `slots{worker="a",worker="b"} 10`. For example, `slots 7` remains usable for async capacity when a sync-only `latency` rule reads `NaN` and `Async.UseMetrics` is false. An invalid `slots` value blocks every path requiring that capacity. All selected series that fit the configured scrape limits participate in the evaluation.

The leader speeds up collection for a waiting function or a pressured pod. It compares locally tracked calls on that pod with its reported capacity. Remote execution counts contribute to function activity. A gateway never attributes the entire function's traffic to each individual pod.

The pending limit defaults to 128 **per function per gateway**. Zero disables waiting. A full waiting list returns 429. The wait budget begins with readiness or capacity waiting and defaults to `DefaultSync.HttpTimeout` (normally 120 seconds). Expiry returns 503. Waiting leaves request bodies in the bounded HTTP transport. Disconnecting removes the waiter. The wait budget ends at dispatch. The proxy forwards the upstream status, end-to-end headers and body, including SSE bytes, and aborts a truncated response. It never injects events or replays the stream.

In Local mode, one released slot wakes one waiting request for the same function. A new capacity sample lets all waiting requests for that function check eligibility again. If a selected target becomes invalid before transmission, the gateway can release it and select a target once more within the original wait budget. The `slimfaas_admission_local_reselections` counter records these attempts. A change away from Local mode, an expired deadline or another invalidation stops the handoff. Once application transmission may have started, the gateway never resends the request.

Scaling and `/debug/scaling/simulate` use the same [HTTP demand calculation](autoscaling.md#http-demand). By default, sustained waiting can request extra replicas using these pod limits. A waiting request can wake a function. Running HTTP requests, open streams, committed queue deliveries and incomplete gateway reports prevent unsafe reductions. A new leader reads queue work from the replicated snapshot on its first pass.

Even without an annotation, the gateway rechecks the policy after protocol discovery. When Default starts tracking HTTP demand during discovery, the gateway counts the call through the end of the response. If a pod selection policy becomes active during readiness or discovery, the gateway returns 503 before sending. A new request uses the new policy. When a second replica becomes ready during protocol discovery, an existing strict request can still use its own charged slot on the original eligible pod.

Upgrade every gateway before enabling strict admission. Its guarantee covers committed limits. A partition or leader change can delay dispatch. A disconnected caller after dispatch can leave the backend outcome unknown. Such a strict reservation stays occupied until confirmed completion or removal of that pod incarnation. The sync wait limit includes cleartext protocol discovery. At transport handoff, the gateway rechecks the selected pod, current admission mode, required samples and any strict claim. Every mode rejects samples from a previous leader term. A timeout before dispatch returns HTTP 503 and releases the reservation. After dispatch, the wait limit no longer applies to the response stream. Disabling strict admission stops new claims. A metric-filtered queue counts retained claims and running durable streams when choosing among pods. SlimData rechecks both limits at commit. Before retiring claims for missing pods, the leader requires a complete inventory started after it took leadership. It also checks the observation against the grant at commit time. Native Local dates topology at the start of the supervisor request. A desired scale-down hides a replica from routing immediately. Its reservation stays charged until the supervisor confirms process exit. Docker discovery keeps the previous snapshot on a failed list and withholds retirement evidence on incomplete inspections. The leader continues tracking unresolved exchanges on live pods and releases their capacity after confirmed pod replacement. When a deployment disappears from a complete inventory, the leader retires its budget while preserving any live reservations and outstanding callback proofs. A stale lease alone cannot free it. Request cleanup normally waits up to 50 ms for a release. During shutdown the gateway joins outstanding confirmed releases for up to two seconds, including releases already running in the background. If the batch queue rejects the release before publication, one background task retries the same claim with backoff. The claim continues to count until the release commits or the pod incarnation disappears. Monitor [admission metrics](opentelemetry.md#http-admission) and try the Guided Tour to [share worker slots](guided-tour.md#share-seven-worker-slots) and [route inference streams by KV cache pressure](guided-tour.md#route-streaming-inference-by-kv-cache-pressure).

### HTTP versions and streaming

Configure the two sides of the proxy independently. The [application listener](get-started.md#http-listeners) accepts client connections. SlimFaas uses `Auto` for outgoing requests by default. It applies to synchronous calls, queued deliveries, Pub/Sub and Durable Streams. No annotation is required.

To override the protocol or connection limits for one function, add `HttpTransport` inside `SlimFaas/Configuration` alongside any existing timeouts and retry policies. This example keeps automatic detection and allows up to four pooled connections to the same destination.

```yaml
annotations:
  SlimFaas/Function: "true"
  SlimFaas/Configuration: |
    {
      "HttpTransport": {
        "MaxConnectionsPerServer": 4
      }
    }
```

| Protocol | Connection to the function |
|---|---|
| `Auto` (default) | On HTTPS, negotiate HTTP/2 or HTTP/1.1 using ALPN. On plain HTTP, detect h2c before sending the request and otherwise use HTTP/1.1. |
| `Http11` | Use HTTP/1.1 and skip detection. |
| `Http2OrLower` | On HTTPS, negotiate HTTP/2 or HTTP/1.1 using ALPN. Plain HTTP uses HTTP/1.1. |
| `Http2` | Require HTTPS and HTTP/2. Negotiation fails if the destination only supports HTTP/1.1. |
| `H2c` | Use HTTP/2 prior knowledge on a cleartext HTTP endpoint. The server must accept the HTTP/2 preface directly. |

`UseTls` defaults to false. Set it to true to use HTTPS on the selected function port, including when the base URL template uses HTTP. An HTTPS URL stays HTTPS. Use a certificate trusted by SlimFaas that matches the destination host. For direct pod routing the host can be a pod IP. Configuring both `UseTls` and `H2c` is invalid.

#### Automatic detection on plain HTTP

Each SlimFaas node probes one ready replica on a separate TCP connection, or starts the probe on first use. It sends the HTTP/2 connection preface and an empty SETTINGS frame. It selects h2c only after receiving valid server settings. The probe carries no application headers, credentials or body. Concurrent requests for the same function share the probe and can cancel their own wait independently.

Each node caches the result **by function name** for five minutes. Replicas of a function must support the same protocol, including during rolling updates. Changes to replica IPs, ports or counts (even scaling to zero) preserve the choice. Removing the function or leaving cleartext `Auto` clears the entry. Requests still use the selected replica's address and port, with separate connections per destination. HTTPS negotiates the protocol on each new connection using ALPN.

A timeout (one second), reset or inconclusive reply leads to HTTP/1.1 for up to five seconds. A successful HTTP/1.1 response confirms the choice for five minutes. A transport failure invalidates the choice for a future request. SlimFaas never resends a synchronous request to switch protocols. Durable retries still follow the configured delivery policy.

HTTP/1.1 servers may log a rejected `PRI` request for the probe. Set `Protocol` to `Http11` to prevent probes, or to `H2c` for a known HTTP/2-only port. For a load-balanced hostname, use a protocol that all backends support. Probe sockets are short-lived and separate from the application connection pool.

#### Connection limits and streaming

HTTP/2 streams share a connection. `EnableMultipleHttp2Connections` defaults to `true`, so SlimFaas can open another connection when all available streams are busy. This lets new requests proceed while long-lived SSE streams occupy the first connection. Set it to `false` to queue requests until a stream becomes available.

`MaxConnectionsPerServer` defaults to `128`. Each SlimFaas node opens connections on demand up to this limit per destination and transport configuration. The limit counts TCP connections for both HTTP/1.1 and HTTP/2. Each HTTP/2 connection can carry multiple streams. Functions with the same settings share a pool. Set a positive value to override the limit independently of the function's execution slots.

The synchronous proxy streams uploads and responses, including SSE. It removes connection-specific headers and fields named by `Connection`, forwards redirects to the caller and keeps cookies under caller control. Negotiation adds no application retry. If the function fails after response headers have been sent, SlimFaas aborts the response. HTTP/2 keeps unrelated streams open. For applications that implement SSE replay, reconnect with their original `Last-Event-ID`. SlimFaas forwards that header and leaves event bytes unchanged.

---

## 7. The DependsOn Annotation

You can also add a `DependsOn` annotation to specify that your function should wait for certain other pods to be ready before it scales up from zero. For example:

```yaml
metadata:
    annotations:
        SlimFaas/Function: "true"
        SlimFaas/MinIdleReplicas: "0"
        SlimFaas/MinActiveReplicas: "1"
        # ...
        SlimFaas/DependsOn: "mysql,fibonacci2"
```
- **mysql** and **fibonacci2** are the names of other deployments/statefulsets in the same namespace.
- SlimFaas will not scale the current function (e.g., `fibonacci1`) unless all pods listed in `DependsOn` are in a ready state and meet their own minimum replicas.

This is useful in scenarios where your function must not start until a database or another dependent function is confirmed running.

## 8. Scheduling Function Wake-Up and Scale-Down
Put `SlimFaas/Schedule` on the pod template of a Deployment or StatefulSet. Each
`WakeUp` time counts as activity. Each `ScaleDownTimeout` entry selects the inactivity
timeout in seconds (`Value`) and optional replica minimums for that part of the day.

```yaml
spec:
  template:
    metadata:
      annotations:
        SlimFaas/Function: "true"
        SlimFaas/MinActiveReplicas: "2"
        SlimFaas/MinIdleReplicas: "1"
        SlimFaas/Schedule: |
          {
            "TimeZoneID": "Europe/Paris",
            "Default": {
              "WakeUp": ["08:00"],
              "ScaleDownTimeout": [
                { "Time": "09:00", "Value": 43200, "MinActiveReplicas": 3 },
                { "Time": "19:00", "Value": 3600, "MinIdleReplicas": 0 }
              ]
            }
          }
```

| Paris time | Minimum while active | Minimum after inactivity | Inactivity timeout |
| --- | ---: | ---: | ---: |
| 09:00–19:00 | 3 | 1 | 12 hours |
| 19:00–09:00 | 2 | 0 | 1 hour |

A window starts at its specified local time. Omitted fields use the deployment
annotations or their defaults. With multiple entries, the last window continues
past midnight. A single entry applies from its start until local midnight.
A window change updates the minimums. `WakeUp` or a request through SlimFaas
supplies activity. At 19:00, three busy replicas can continue serving traffic.

## 9. Key Annotations for Functions

Before you start calling functions, ensure you add the necessary annotations to your Kubernetes Deployments or StatefulSets:

- **`SlimFaas/Function: "true"`**
  Activates SlimFaas auto-scaling and routing for this pod. Without this annotation, SlimFaas will ignore the pod.

- **`SlimFaas/MinIdleReplicas: "0"`**
  The minimum number of replicas to maintain for the function. Setting `0` allows the function to scale down to zero after inactivity.

- **`SlimFaas/MinActiveReplicas: "1"`**
  The minimum number of replicas while active (default `1`). A request through SlimFaas can raise a function from one running replica to two.

The legacy names `SlimFaas/ReplicasAtStart` and `SlimFaas/ReplicasMin` map to the active and idle minimums respectively. SlimFaas logs a migration warning per function and old name. The new names take precedence, including inside schedule entries.

- **`SlimFaas/TimeoutSecondBeforeSetReplicasMin: "300"`**
  The number of **inactivity seconds** after which the function will scale down to `MinIdleReplicas`. (Default is often `300` seconds.)

- **`SlimFaas/NumberParallelRequest: "10"`**
  The maximum number of concurrent requests allowed for all replicas. Additional requests will queue until a slot frees up.

- **`SlimFaas/NumberParallelRequestPerPod: "10"`**:
  The maximum number of concurrent requests allowed per pod. Additional requests will queue until a slot frees up.


```yaml
# Example snippet from a Deployment
metadata:
    annotations:
        SlimFaas/Function: "true"
        SlimFaas/MinIdleReplicas: "0"
        SlimFaas/MinActiveReplicas: "1"
        SlimFaas/TimeoutSecondBeforeSetReplicasMin: "300"
        SlimFaas/NumberParallelRequest: "10"
        SlimFaas/NumberParallelRequestPerPod: "10"
```

---

## 10. Asynchronous Function Execution: Control Callback Mode

See [deferred completion callbacks](async-functions.md#deferred-completion-callbacks) for execution headers, timeout handling, and HTTP/WebSocket completion. A callback never sends a later response on the original caller connection.

Function HTTP connections have a maximum pooled age of five minutes. Expiry
retires a connection after its active request/response finishes; it does not add
an invocation retry. SlimData batch, file-transfer and cached cluster-peer pools
use two minutes. Request deadlines and TLS opt-in settings keep their existing
behavior. A pool lifetime bounds connection reuse, while Kubernetes readiness
and destination-cache updates determine which pod address is selected. See the
[connection audit](reliability/2026-11-16/http-client-audit.md) for policies and
validation limits.

For Deployment and StatefulSet functions, cached destinations are invalidated by
pod identity and resource-version changes as well as controller changes. A
StatefulSet pod replacement or a single NotReady/terminating pod in a ready pool
must not retain the previous destination list. During Kubernetes API outages the
last successful snapshot remains available; successful LIST/watch recovery
reconciles it with current pods. Connection expiry does not replace this refresh.

The async worker also retains local ownership when a later dequeue returns a
newer reservation for an ID whose HTTP exchange is still in flight. It waits for
that exchange rather than starting a parallel delivery. A terminal response
completes the ID once; a nonterminal response can use the already-reserved retry
without consuming it through an older failure callback. That retry waits for a
ready function and keeps its original deadline. Expired reservations remain
subject to the existing retry/DLQ policy, and a follower does not start them.
This does not provide exactly-once execution after an unknown network outcome or
leader failure. Sync invocation remains one application-level send.
