# Asynchronous Functions

Async functions separate **durable acceptance** from execution. Call
`/async-function/{function}/{path}` with the application's HTTP method, query,
headers and body. SlimFaas returns **202 Accepted after the queue mutation is
durably committed**, without waiting for a ready replica or an application result.
Delivery is at least once: make handlers idempotent.

```bash
export BASE_URL=http://127.0.0.1:30020
curl -i -X POST "$BASE_URL/async-function/fibonacci1/fibonacci" \
  -H 'Content-Type: application/json' --data '{"input":10}'
```

For bodies larger than 1 MiB, SlimFaas commits and validates internal offload
metadata before enqueueing the request that references the body.
See [Functions](functions.md) for shared visibility, dependencies, wake-up,
replica bounds and configuration, and the [async Guided Tour](guided-tour.md#4-queue-work-retry-and-complete-callbacks)
for executable examples, including failure repair and replay.

[HTTP/2](functions.md#http-versions-and-streaming) applies to queue deliveries independently of the client's submission protocol. Deferred completion callbacks use the configured application listener. A disconnect after acceptance does not cancel the queued job. Delivery retains its element ID and retry policy. The existing 202 API records execution status and does not retain response bodies for SSE replay.

Gateways validate the original pop transaction for internal acknowledgements in every admission mode. A previous gateway cannot settle a new attempt after a leader or policy change. A strict or metric-filtered return waiting for publication keeps its terminal queue entry and offloaded body until the transport owner settles. A leadership change invalidates unsent work, including ordinary deliveries still waiting on file recovery or protocol discovery. On shutdown the worker cancels pre-send waits and spends up to two seconds returning unsent attempts and recording responses from requests already sent. A blocked body disposal does not prevent either operation.

The dispatch deadline starts at dequeue. File recovery and cleartext HTTP protocol discovery share that deadline. If it expires before the application request starts, SlimFaas returns the unsent attempt by its original proof. An expired or replaced attempt cannot overwrite an intervening DLQ decision. If SlimData rejects a strict preparation failure before publication, the gateway retries that settlement with capped backoff and returns the unsent siblings without consuming their attempts.

## Optional admission budgets

By default all four budgets are zero (disabled). Set the same values on every
gateway. These example limits illustrate the [three-gateway experiment](reliability/2026-12-30/lts-admission.md).
Size them for your workload before enabling them.

```bash
export SlimFaas__AsyncAdmission__MaxQueueMessages=160
export SlimFaas__AsyncAdmission__MaxQueueBytes=786432
export SlimFaas__AsyncAdmission__MaxFileBytes=33554432
export SlimFaas__AsyncAdmission__MinFreeDiskBytes=21474836480
export SlimFaas__AsyncAdmission__ResumePercent=75
```

* **Per function**, each gateway checks the local applied queue count and
  serialized value bytes, including unresolved deliveries, plus its own
  pending submissions. Inline reservations are adjusted to serialized size
  before enqueue. An offloaded value enters the byte count on application.
  The body behind its reference consumes a separate budget.
* **Per instance**, Files tracks current internal bodies on disk, including
  replicated bodies and internal backing files for public uploads, plus
  reservations for new async writes. A local write replaces its reservation.
  Historical versions, filesystem overhead and temporary copies can take
  additional space. The free-space check uses the Files filesystem.
  Files pressure alone leaves inline submissions available.
* A body larger than `SlimFaas__AsyncBodyOffloadThresholdBytes` (default
  1048576) uses Files. Known sizes reserve before writing. Without a length,
  the gateway probes up to the threshold plus one byte, then reserves at
  least that amount and normally `SlimData__Files__UnknownLengthReservationBytes`
  (default 256 MiB). Actual bytes can exceed this estimate. A 32 MiB budget
  rejects such unknown-length offloads even when empty.
* `ResumePercent` accepts 1–99 and defaults to 75. A pause clears when the
  triggering usage drops to its low watermark (120 messages or 24 MiB
  in this example). After a **free-space** pause the 20 GiB floor needs
  5 GiB of extra free space to reopen. Each new attempt checks all applicable
  limits again. A burst on another gateway can overshoot these local checks.

Start with measured completion rate times tolerated backlog age, then allow
for in-flight work and the largest serialized item. Budget total disk across
functions and replicas, including WAL, overlapping snapshots, retries, repair,
other writers and writes during replication lag. Keep additional headroom as
gateway count increases. Monitor peak excess and drain time before raising a limit.

Access checks run first. A known oversized HTTP request gets **413**.
A budget refusal before publication returns **429** with `Retry-After: 1`.
Back off with jitter. Only **202** with `SlimFaas-Element-Id` proves durable
acceptance. **503** indicates unavailability. If a response is lost or a
commit could have started, reconcile the operation before retrying. Use
an application idempotency key. A retry can create another queue element.

With any budget enabled, initial readiness waits for a ready Raft sample
that has applied the sampled commit. Background checks run every 250 ms.
Loss of readiness or over five seconds without catching up makes the required
view unavailable. Disk inventory is built once in the background and updated
on changes. A missing or stale storage sample blocks only new offloads that
need the Files check. Unavailable checks return **503**. These checks cover
new public async submissions. Existing deliveries, callbacks, DLQ replay,
public file transfers, repair and Raft replication continue independently.

Monitor `slimfaas_async_admission_refused_total{reason}`, `paused{budget}`,
`resumed_total{budget}`, `peak_excess{budget}`, `file_bytes{state}` and
`view_age_seconds{view}`, all with the `slimfaas_async_admission_` prefix.
Excess is the largest observed since process start in messages or bytes.
Age −1 indicates an unavailable view. Labels omit function and request IDs.

## Adaptive body offload

The default high watermark is zero. To try the policy on a stable three-node
cluster, first provision independent durable Files storage on each node.
Enable the following settings consistently across gateways.

```bash
export SlimData__Files__RequiredDurableCopies=2
export SlimData__Files__DurableWrites=true
export SlimFaas__AdaptiveOffload__HighBytes=67108864
export SlimFaas__AdaptiveOffload__LowBytes=33554432
export SlimFaas__AdaptiveOffload__MinimumBodyBytes=65536
```

Each public async submission samples its function's local applied queue
value bytes. At or above the high watermark, new bodies at least
`MinimumBodyBytes` use Files. At or below the low watermark the gateway
resumes the normal body threshold. Between them it retains the last
decision. A restart resets the decision. Already queued bodies, retries,
callbacks and dead letters retain their original representation. Sampling
can lag other gateways. Keep the admission budgets above the switch point
with room for in-flight submissions, file metadata and disk headroom.

The minimum is 64 KiB, capped by the normal body threshold. Small requests
stay inline. The queue measurement excludes object overhead, Files data and
other state. Use the existing Files budget for disk pressure. Two distinct
durable proofs and Raft publication of the reference are required before
HTTP 202. Outside a three-member configuration the gateway keeps the
normal threshold. A change detected while preparing an adaptive offload
fails the submission. Do not enable this experiment during membership
changes. The durable Files settings also affect normal uploads.

## Architecture and lifecycle

```mermaid
flowchart LR
    Caller -->|Submit| API[SlimFaas API]
    API -->|Durable enqueue| Queue[(SlimData Raft queue)]
    Queue -->|Committed| API
    API -->|202 Accepted| Caller
    Queue --> Worker[Dispatch worker]
    Worker -->|Ready replica and capacity| Function[HTTP or WebSocket function]
    Function -->|Final status or deferred callback| Worker
    Worker -->|Complete or retry| Queue
    Queue -->|Terminal failure, capture enabled| DLQ[(Function DLQ)]
    Operator[Operator] -->|Inspect, repair, replay| DLQ
    DLQ -->|Atomic fresh execution| Queue
```

```mermaid
sequenceDiagram
    participant C as Caller
    participant S as SlimFaas
    participant D as SlimData Raft
    participant W as Dispatch worker
    participant F as Function
    C->>S: /async-function/name/path
    S->>D: Enqueue and commit
    D-->>S: Durable acceptance
    S-->>C: 202 Accepted
    W->>D: Reserve eligible work
    W->>F: Dispatch within concurrency limits
    alt Final response
        F-->>W: Completion status
        W->>D: Complete, schedule retry, or capture terminal failure
    else Deferred completion
        F-->>W: 202, retain execution and concurrency slot
        F->>S: /async-function-callback/name/elementId/success or error
        S->>D: Commit completion, retry, or terminal failure
    end
    Note over C,S: No later result is sent on the original caller connection
```

## Retry and concurrency

The HTTP worker persists known final responses before clearing local tracking
during a leadership transition. If persisting a queue callback fails, it retains
the completion and its capacity reservation and retries the callback. Internal
offload cleanup follows the committed callback. A completion from an earlier
tracking generation cannot release a replacement dispatch's local slot.

`SlimFaas/NumberParallelRequest` limits concurrent requests for the whole function;
`SlimFaas/NumberParallelRequestPerPod` limits each replica. Dispatch waits for
readiness, dependencies and capacity. A recipient's `202` continues occupying
its slot until a callback or timeout.

During a burst, a worker can include requests that arrived after its queue
snapshot in the same dequeue. The function and per-pod limits still apply.
Single-item dequeues, strict admission and metric-based selection keep their
original request counts.

When several eligible pods have the same load, the worker resumes rotation
after the last pod reserved by the previous successful dequeue. Unused
proposals do not consume turns. The cursor is local to the worker and can
reset on a leader change. With service URL routing the service still selects
the physical destination.

Configure retries through the `SlimFaas/Configuration` annotation:

```json
{
  "DefaultAsync": {
    "HttpTimeout": 120,
    "TimeoutRetries": [2, 4, 8],
    "HttpStatusRetries": [500, 502, 503, 504]
  }
}
```

`TimeoutRetries` contains delays in seconds between attempts.
Final `2xx` except `202` completes successfully. A retryable status or timeout
uses the accepted request's retry policy; nonretryable errors and exhausted
attempts are terminal failures, not successes.

Committed queue mutations signal HTTP and WebSocket workers immediately.
`Workers:QueuesDelayMilliseconds` is a fallback interval for lost signals,
leadership changes and newly eligible retries, not normal polling latency.
`SlimData:QueueLowLatencyEnabled` defaults to `true`;
`SlimData:QueueMutationMaxWaitMilliseconds` defaults to `5` (range 0–225).

Internally offloaded bodies are prepared with bounded parallelism and dispatched
in FIFO order. After a durably committed terminal outcome, a separate cleanup
mailbox removes local artifacts and signals remote copies; convergent orphan
cleanup handles unavailable replicas. Retried requests keep their artifacts.
Retained DLQ payload references remain protected until their last owner is released.

### Admission before dequeue

SlimData owns the durable attempt. The gateway owns the HTTP send and reports its outcome. Use the element ID to deduplicate work at the backend when an uncertain outcome could lead to another execution.

| Event | Effect |
| --- | --- |
| Committed pop | Charge the queue reservation to the selected target. A pending strict exchange also protects capacity if the queue deadline passes. |
| Invalidated before send | Return the exact transaction without spending a retry. With direct pod routing, losing that pod never redirects the reservation to a different pod. |
| POST started | Only an outcome for this attempt can settle it. A leadership change alone cannot establish whether the backend executed it. |
| Backend returns 202 | Keep the queue slot occupied until a callback or timeout, including after a change of mode. |
| Confirmed final response | Apply retry or DLQ policy at commit. Only the committing node can authorize removal of the offloaded body. |
| Unknown outcome | Preserve the strict charge until a confirmed result or retirement of that pod incarnation. |

[Per-pod admission](functions.md#per-pod-admission) applies to initial deliveries and retries. The caller still receives 202 after durable enqueue. If a gateway loses contact with the backend before a response, the queue can retry according to policy. The unresolved exchange still occupies its strict slot until its outcome is known or that pod incarnation disappears. A saturated or ineligible pod leaves work queued without using an attempt. If the pod changes or becomes ineligible during preparation, the gateway returns the unsent delivery with its transaction proof. The next pop keeps the try number and issues a new proof. After preparing an offloaded batch, the worker checks the original deadline and transaction again before dispatch. It skips work that was swept to the DLQ or superseded during the file pull. A full command queue triggers a retry of the same unsent return. When the DLQ is absent or disabled, strict and metric-filtered pops keep a pending return across timeout sweeps. Other ready items can still run. An expired pending return contributes no dispatchable or waiting demand.

### Recover an ambiguous HTTP delivery

If a gateway disappears after a pop, the backend may already have processed the request. SlimFaas keeps the job and its offloaded body in the queue. Once the deadline passes, the job appears in quarantine until a matching outcome or return arrives, or an operator explicitly requeues it. This also covers pending attempts restored from a snapshot. Enabled DLQ capture continues to use its normal timeout policy.

Use the [DLQ access policy](#dead-letter-queues) even for a function with capture disabled. The gauge `slimfaas_http_quarantined_attempts{function="worker"}` is available at `/data/dead-letters/-/metrics`. Attempts are ordered by expiry time, then by element ID. Use `NextCursor` as the URL-encoded `after` parameter to read the next page.

```bash
curl -fsS "$BASE_URL/data/dead-letters/worker/quarantine?limit=100"
```

Each item includes `Id`, `TryNumber`, `ExpiredAt`, `Version` and `CanReplay`. Strict delivery requires the original transport reservation to be gone. A missing gateway or elapsed deadline alone cannot release it. Metric-filtered Local and Default deliveries have no strict slot.

**Check the backend's delivery records before requeueing.** A replay can repeat side effects. If the operation is safe to repeat and `CanReplay` is true, use the exact ID and version from that page.

```bash
id='replace-with-element-id'
version='replace-with-version'
curl -i -X POST -H "If-Match: \"$version\"" \
  "$BASE_URL/data/dead-letters/worker/quarantine/$id/requeue"
```

HTTP 202 confirms the original item is back in the queue with its try number preserved. After opening the retained body, SlimFaas checks that the HTTP deployment still exists, even when scaled to zero. A missing deployment returns HTTP 409 and leaves the quarantine version unchanged. If the file is unavailable, the attempt remains in quarantine and you can retry the same version once access is restored. SlimData rechecks the version, deadline and reservation at commit.

**After an ambiguous replay, callbacks must include the new delivery’s producer token.** The requirement survives snapshot restoration, another unsent return and a switch to Local or Default. An ID alone or an earlier delivery’s token returns HTTP 409. A competing return, a changed attempt or a duplicate replay returns HTTP 409. A missing or malformed version header returns HTTP 400.

On loss of leadership, cancelling a local send leaves the queue to apply its timeout policy. A real HTTP response can still settle the exact transaction after failover. The worker returns retries reserved behind a local send when ownership changes or the host stops. A new dispatch clears the previous attempt’s callback flag even if DLQ capture has since been disabled.

During graceful shutdown the worker stops starting new sends. It uses one two-second window to persist observed responses and return unstarted deliveries concurrently. A slow or failed body close cannot prevent the other returns. Only an explicit rejection before publication triggers a retry. Each response settles independently.

A protocol configuration error before transport counts as a preparation failure. A lost transport response keeps the strict reservation charged. Sync wait limits never expire queued work. In either strict mode, a delivery occupies shared capacity through its response or, for a deferred 202, through callback or attempt timeout. With `Async.UseMetrics: false`, a queue-depth rule may block sync calls while an async delivery uses a free slot. An unavailable or zero dynamic capacity still blocks both paths.

## Deferred completion callbacks

The **caller-facing 202** means durable enqueueing. Independently, a **function
returning 202** enables deferred completion: SlimFaas waits for that execution's
callback, not on the original caller connection.

HTTP deliveries include:

| Header | Meaning |
|---|---|
| `SlimFaas-Element-Id` | Execution ID required for a callback |
| `SlimFaas-Try-Number` | Zero-based attempt number |
| `SlimFaas-Producer-Token` | Forward this private token when [publishing linked Stream messages](streams.md#producer-retries-and-partial-results) to reject stale attempts. Use a distinct `SlimFaas-Idempotency-Key` per output chunk. |
| `Slimfaas-Last-Try` | Lowercase `true` or `false` |

With `TimeoutRetries: [1, 2]`, the three possible deliveries have attempt
numbers `0`, `1`, `2`; only attempt `2` has `Slimfaas-Last-Try: true`.
Earlier versions incorrectly exposed one-based queue attempt numbers and
inverted the final-attempt flag when retries were configured. The correction
also applies to WebSocket async deliveries. Stored retry history and the
number of configured deliveries are unchanged.

Use the real received element ID, not a Stream message ID or an invented UUID:

```http
POST /async-function-callback/billing/{elementId}/success
POST /async-function-callback/billing/{elementId}/error
```

In `Strict`, copy the exact `SlimFaas-Producer-Token` received on this HTTP delivery into the callback request header of the same name. Keep the token private. Send the callback after SlimFaas records the backend's 202. An invalid, stale, premature or duplicate completion returns 409. For compatibility a missing token is accepted only for an unambiguous first attempt already awaiting its callback, with a rate-limited warning. Every retry requires its own token. These checks apply with and without a Dead Letter Queue. The dispatched attempt determines which checks apply. If a strict 202 times out, a deferred error triggers a retry or the gateway loses the backend response, the retry still requires its own token. Even after switching to Local or Default, an ID-only callback returns 409 both before and after the replacement 202. Use the replacement delivery’s token. An outstanding legacy attempt still accepts its original ID-only callback after a switch to Strict.

A late HTTP response can release its own network reservation. It cannot authorize an ID-only callback after the strict attempt expires. A managed queue retires expired proofs during its normal sweep, retaining the DLQ payload and any unresolved transport reservations.

When a strict delivery has no retries or DLQ and the deferred callback never arrives, the queue worker removes the expired item and its matching callback proof in batches of up to 32 per cycle. It schedules offloaded body cleanup after the removal commits, even if the queue receives no more traffic.

For functions without strict admission, retrying a successful callback after losing its HTTP response returns 200 even if the item is already gone. A late success can still complete the original legacy attempt after timeout while it remains open and no retry has started.

The callback reports completion to SlimFaas; it does not return a delayed
application result to the original caller. Missing callbacks time out and
follow the retry/terminal-failure policy.

[Official WebSocket clients](clients.md) expose the same async completion model:
return the actual status, or return `202` and later use
`SendCallbackAsync(elementId, status)` / `send_callback(element_id, status)`.
Use an application-owned result store or notification mechanism when callers
need results after acceptance.

## Dead Letter Queues

A durable Dead Letter Queue (DLQ) retains terminal failures of accepted
asynchronous HTTP and WebSocket functions. Each function has one DLQ shared
across SlimFaas nodes and replicas. Capture is **disabled by default**.
Sync calls, publications, jobs, and requests rejected before durable acceptance
do not enter these queues.

### Enable capture

```yaml
metadata:
  name: billing
  annotations:
    SlimFaas/Function: "true"
    SlimFaas/Configuration: |
      {
        "DefaultAsync": {
          "HttpTimeout": 120,
          "TimeoutRetries": [2, 4, 8],
          "HttpStatusRetries": [500, 502, 503, 504],
          "DeadLetterQueue": {
            "Enabled": true,
            "MaxAgeSeconds": 604800,
            "MaxLength": 10000
          }
        }
      }
```

The default retention is seven days and 10,000 entries per function. Both
limits must be positive integers. Age starts at terminal failure, not initial
acceptance. Expiration and oldest-first count eviction release payload
references. These are count/age limits, **not byte quotas**; existing admission
and global storage limits still apply. New entries use the current age limit;
changing it does not rewrite existing expiration timestamps.

Final 2xx responses except 202 complete successfully. A 202 keeps the execution
pending, including its concurrency slot, until a completion callback or timeout.
Failures use the accepted request's retry policy. A nonretryable non-success
response enters the DLQ immediately; exhausting retries also enters the DLQ.
The stored reason distinguishes `RetriesExhausted`, `NonRetryableResponse`,
`DeliveryTimeout`, `CallbackError`, `CallbackTimeout`, and `TransportError`.

```http
POST /async-function-callback/billing/{elementId}/success
POST /async-function-callback/billing/{elementId}/error
```

Disabling capture or removing a function does not purge retained entries.
They remain inspectable/deletable until retention ends; replay requires the
same function to exist. Retained messages never run automatically, consume
execution slots, keep functions awake, or contribute to executable backlog.

### Visibility and dashboard defaults

```json
{
  "SlimFaas": {
    "EnableFront": true,
    "DeadLetterQueue": {
      "DefaultVisibility": "Private",
      "EnableFront": false
    }
  }
}
```

`Private` reuses the existing trusted-caller policy and returns 404 for
unauthorized callers. It protects all DLQ reads, bodies, actions, replay
receipts, metrics, and live summaries/activity. Public function visibility,
Data visibility, and `ExposeDataMetadata` do not grant DLQ access.

**Setting `DefaultVisibility` to `Public` explicitly exposes original payloads
and management actions, including replay and deletion.** Do this only in a
trusted environment or behind an independently authenticated gateway.

The two dashboard surfaces require both `SlimFaas:EnableFront` and
`SlimFaas:DeadLetterQueue:EnableFront`, plus caller authorization. The specific
front flag does not disable REST APIs or capture. In environment variables:

```bash
export SlimFaas__DeadLetterQueue__EnableFront=true
export SlimFaas__DeadLetterQueue__DefaultVisibility=Private
```

Dashboard links:

- `/#/dead-letters`: searchable function catalog.
- `/#/dead-letters/billing`: filtered, paginated retained messages.
- `/#/dead-letters/billing/messages/{messageId}`: details and replay lineage.
- Live Stream > Traffic: one box per function combines its asynchronous queue
  and DLQ, with separate queued/retained counters (including zero), function/event
  filters, and links from queue/function details and journal entries. Retained
  failures remain visible after function removal; job queues stay separate.

![Combined asynchronous queue and DLQ counters in live traffic](images/dashboard/traffic-async-dlq.png)

Bodies load only after **Preview body** or **Download body**. Preview is capped
at 64 KiB, marks truncation, and displays HTML/JSON as inert text. Download
streams the original bytes with the original content type as an attachment.
Neither opening the page nor inspecting a body wakes a function.

#### Illustrated example

These captures use a real three-node native-local cluster with synthetic
`billing` requests returning HTTP 400 and an empty `notifications` DLQ.
After fixing the application, the **Requeue** action creates a new execution
and the Traffic journal records `dead letter requeued`. The HTML example has
a 2.1 MiB offloaded body; its 64 KiB preview remains inert.

![Function catalog with three retained billing failures and an empty notifications queue](images/dashboard/dlq-catalog.png)

| View | Example |
|---|---|
| [Filtered message list](images/dashboard/dlq-messages.png) | Failure reason, HTTP status, attempts, retention and request sizes |
| [Message detail and JSON preview](images/dashboard/dlq-message-detail.png) | Original request, replay/delete actions and explicit body download |
| [Bounded HTML preview](images/dashboard/dlq-bounded-preview.png) | Inert text, truncation notice and full-body download |
| [Overview function details](images/dashboard/dlq-function-details.png) | Retained count and direct DLQ link |
| [Traffic queue details](images/dashboard/dlq-traffic-details.png) | The function queue shows its retained count and a link to manage dead letters |
| [Replay event journal](images/dashboard/dlq-replay-journal.png) | The event filter isolates the requeued message and links to its dead letter |
| [Mobile catalog](images/dashboard/dlq-mobile-catalog.png) | Responsive navigation and horizontally scrollable inventory |

### Management API

| Method | Route | Result |
|---|---|---|
| GET | `/data/dead-letters` | Function catalog |
| GET | `/data/dead-letters/{function}` | Summary, retention and revision |
| GET | `/data/dead-letters/{function}/messages` | Message metadata page |
| GET | `/data/dead-letters/{function}/messages/{messageId}` | Original request metadata and failure |
| GET | `/data/dead-letters/{function}/messages/{messageId}/body` | Original body; byte ranges where seekable |
| POST | `/data/dead-letters/{function}/messages/{messageId}/requeue` | Durable replay receipt |
| DELETE | `/data/dead-letters/{function}/messages/{messageId}` | Delete retained failure |
| GET | `/data/dead-letters/-/metrics` | Access-controlled Prometheus metrics |

Identifiers are safe path segments. Pages default to `limit=100`, at most 500.
Pass the opaque `NextCursor` back as URL-encoded `after`. Catalogs accept a
function `prefix`; message lists accept `reason` and `httpStatus`, applied
before oldest-first pagination. Listing does not consume messages or include
bodies/full request headers. Details can contain application headers and query
strings and should be treated as sensitive.

```bash
curl "$SLIMFAAS/data/dead-letters?limit=100"
curl "$SLIMFAAS/data/dead-letters/billing/messages?reason=NonRetryableResponse&httpStatus=400"
curl "$SLIMFAAS/data/dead-letters/billing/messages/$MESSAGE_ID"
curl -OJ "$SLIMFAAS/data/dead-letters/billing/messages/$MESSAGE_ID/body"
curl -X POST "$SLIMFAAS/data/dead-letters/billing/messages/$MESSAGE_ID/requeue"
curl -X DELETE "$SLIMFAAS/data/dead-letters/billing/messages/$MESSAGE_ID"
```

Responses: 200 read, 202 durable replay, 204 deletion, 400 invalid input,
404 absent/expired/inaccessible, 409 function or required payload unavailable,
429 admission capacity, and 503 temporary cluster/storage unavailability.
A blocked replay leaves the retained entry intact.

### Replay and recovery guarantees

Capture, deletion, retention, and replay are committed through SlimData/Raft.
Replay receipts use the generated MemoryPack serializer directly, retaining the
same stored bytes without generic virtual formatter dispatch in Native AOT builds.
Capture preserves the accepted request, retry history, failure time, and
inline or internally offloaded payload references in the same state transition
that removes it from the executable queue. Persistence failures are reported
and retried; a pending completion is not deliberately dispatched again just
to retry its transfer.

Replay atomically removes the retained entry and inserts a fresh execution in
the **same function's normal queue**. It preserves method/path/query/body and
application headers, generates fresh SlimFaas execution headers, resets attempts,
uses current retry settings, and participates in normal backpressure,
concurrency, wake-up, and autoscaling.

Concurrent/repeated replays return the same receipt for 24 hours, with
`DeadLetterId`, `OriginalElementId`, `ElementId`, and `Function`. An uncertain
response should be retried with that same DLQ ID. After receipt expiration
it returns 404, never inserts a second copy. Old callbacks cannot complete
the new element. A replay that fails again creates another DLQ entry with
lineage back to the original execution.

**202 means requeued, not processed successfully.** Application delivery is
still at-least-once; handlers must tolerate duplicate/partial side effects.

### WebSocket clients

Both SDKs already send a JSON configuration string; no new wire field is needed.
The runtime now validates and honors that string for retry/DLQ configuration.
All clients sharing a function name must use identical configuration.

```csharp
var config = new SlimFaasClient.SlimFaasClientConfig
{
    FunctionName = "billing",
    Configuration = """{"DefaultAsync":{"HttpTimeout":120,"DeadLetterQueue":{"Enabled":true}}}"""
};
```

```python
import json
from slimfaas_client import SlimFaasClientConfig

config = SlimFaasClientConfig(
    function_name="billing",
    configuration=json.dumps({"DefaultAsync": {"DeadLetterQueue": {"Enabled": True}}}),
)
```

Return the actual completion status from an async handler. For deferred work,
return 202 and send the existing explicit callback with its execution ID.
An offloaded body is loaded before delivery through the existing base64
WebSocket contract; that transport still materializes the body in memory.
The Python client's receive limit applies to the entire JSON/base64 envelope.
Older clients inherited a 1 MiB cap, causing a 1009 disconnect for valid larger
bodies. Current clients use a configurable, bounded 32 MiB envelope limit;
see [client limits](clients.md). Prefer file references when envelope overhead
or concurrent in-memory deliveries exceed the worker's budget.
See [client documentation](clients.md) and SDK examples.

### Observability and upgrades

`/data/dead-letters/-/metrics` exposes `slimfaas_dead_letters`,
`slimfaas_dead_letter_transitions_total{function,outcome}`, and node-local
`slimfaas_dead_letter_persistence_failures_total`. Scrape through an authorized
caller or authenticated gateway. These metrics deliberately do **not** enter
the generally accessible `/metrics` endpoint, which would bypass DLQ privacy.
Transition totals are persisted; do not sum the same replicated totals across
nodes. Persistence failures are local counters.

Authorized `state` SSE frames contain up to 500 DLQ summaries. Activity contains
only bounded transition/identity metadata, never bodies, full headers, or query
strings. Committed `dead_lettered`, `dead_letter_requeued`, `dead_letter_deleted`,
`dead_letter_expired`, and `dead_letter_evicted` events are best effort and can
be sampled/missed; use snapshots/API revisions as the source of truth.
The durable recent-transition window is bounded to 128 events per function,
not an exhaustive audit log. Structured logs include message IDs without bodies.

This feature advertises **SLDC/3**. Upgrade all Raft members together: mixed
SLDC/1, SLDC/2 and SLDC/3 nodes refuse mutation traffic until compatible.
Existing queue snapshots, WAL commands, and producer receipts remain readable.
See [unified batching](slimdata-unified-batching.md).

### Native local exercise

For a repeatable demonstration without editing application code, follow the
[Guided Tour's repair exercise](guided-tour.md#repair-and-replay-a-dead-letter).
The standard demo includes its sample handler and a shared, run-scoped dependency
flag with a ten-minute TTL; the replay completion marker proves the fresh
execution actually succeeded. No additional feature configuration is needed.
Public DLQ management in the demo permits inspection, replay and deletion;
keep it isolated from untrusted users.

For a manual application-fix experiment instead:

```bash
dotnet run --project src/SlimFaas -- local up -f ../../slimfaas.local.yaml
```

In another terminal:

```bash
export SLIMFAAS=http://127.0.0.1:30020
# Invalid JSON input is accepted by the gateway but fails in the sample handler.
curl -X POST "$SLIMFAAS/async-function/fibonacci1/fibonacci" \
  -H 'Content-Type: application/json' --data '{"Input":"not-a-number"}'
curl "$SLIMFAAS/data/dead-letters/fibonacci1/messages"
```

Inspect the retained body and failure in the dashboard. Fix the sample handler
to accept this input (or deploy the corrected application), then requeue the
same message. The payload is immutable: editing a failed message is not a
repair mechanism. Replaying before fixing the handler produces a new failure,
not a successful job. Delete the retained entry when it is no longer needed.
