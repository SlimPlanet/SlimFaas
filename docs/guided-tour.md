# Discover SlimFaas Step by Step

Keep the SlimFaas dashboard open while sending requests from a second terminal or Bruno. Follow a request from the caller to a function, through a queue, or into a job, then explore the data APIs.

In **Live Stream**, blue circles represent requests, purple diamonds publications and amber squares queue messages. Power icons show sleeping, starting and ready functions. Selecting an actor highlights its traffic; enable **Isolate selection** to hide other connections. Use **Filters → Animation speed** to slow the visual trip for inspection; it does not change request processing speed.

## Prepare your workspace

Complete one of the [three installation guides](get-started.md) first. This tour uses the supplied Fibonacci demos, including the base Compose services. Run commands in Bash from the cloned repository root, or from the extracted precompiled local demo directory. Use the repository checkout for the Kubernetes exercises. Install `curl` and `jq`; Bruno is an alternative to the terminal examples.

On Windows, use **Git Bash** for the commands and scripts below; WSL is not required. Git Bash includes cURL, but `jq` is a separate prerequisite. Run `command -v curl jq` and `jq --version` before starting. If either tool is missing, install it and add its directory to this terminal's `PATH`. PowerShell can start the local bundle with `start.ps1`; its syntax is different from these Bash examples.

```bash
# Native local mode:
export BASE_URL=http://127.0.0.1:30020
# Kubernetes port-forward or Docker Compose: use this instead:
# export BASE_URL=http://127.0.0.1:30021

# Unique identifiers keep each run independent.
export TOUR_ID="tour-$(date +%s)-$$"
```

On Kubernetes, run `kubectl -n slimfaas-demo port-forward svc/slimfaas-private 30021:5000` in a separate terminal. Keep it open for the entire tour, including the dashboard, jobs, callbacks and Streams. The optional public NodePort serves function invocations only.

Open `$BASE_URL/` in your browser. The live network map opens immediately. Select a function or job to see its details, or use **Views → Overview** for the tables. Animations are live: open the page before running the requests. Replica state may take a few updates to appear.

### Use Bruno

[Download the Bruno collection](https://slimfaas.dev/downloads/slimfaas-demo.zip) and extract it, or open `demo/bruno-slimfaas-demo` from the checkout or local bundle as a collection. Select **Local**, **Kubernetes** or **Compose**. Run the **Tour** folder in sequence. Its requests capture generated IDs and contain assertions; do not run dependent requests in parallel.

With the [Bruno CLI](https://docs.usebruno.com/bru-cli/runCollection) installed:

```bash
cd demo/bruno-slimfaas-demo
bru run Tour -r --env Local
cd ../..
```

The **Manual** folder contains persistent connections, callback diagnostics and operations whose result depends on the environment. Run those individually, following their request documentation. The collection contains only portable sample content; it does not need files from the original author's machine.

For a repeatable terminal check on native local or Compose:

```bash
BASE_URL="$BASE_URL" bash demo/smoke-tour.sh
```

On Kubernetes, include the two-namespace NetworkPolicy checks in the same run. Use the context of the private port-forward. This requires permission to create a temporary namespace.

```bash
BASE_URL="$BASE_URL" TOUR_KUBE_CONTEXT="$(kubectl config current-context)" bash demo/smoke-tour.sh
```

The script checks readiness, executes the core operations, waits for its Fibonacci
job to succeed, and cleans up only the IDs it creates. The smoke job requests
60 seconds of retention so its completion remains observable. Run the script
again to verify that the demonstration is repeatable. It reports skipped
environment-dependent checks explicitly.

The callback check waits for pending work to become visible in the queue, then
waits for completion. An initial SSE snapshot can still show the empty queue
from before submission, especially across Kubernetes nodes. These bounded
read-only checks never resubmit the callback request.

## 1. Read the cluster state

**Bruno:** `Tour / 01 Status`.

```bash
curl -i "$BASE_URL/health"
curl -i "$BASE_URL/ready"
curl -fsS "$BASE_URL/status-functions" | jq .
curl -fsS "$BASE_URL/status-function/fibonacci1" | jq .
```

`/health` returns `200 OK` when the application responds. `/ready` returns `200 READY` when the node has completed its Raft readiness checks, or `503 NOT_READY` during recovery/startup. Readiness is stronger than liveness.

**In the UI:** locate `fibonacci1`–`fibonacci4`, requested and ready replicas, concurrency settings and dependencies. Down functions can be healthy workloads scaled to zero. A three-node demo also shows SlimFaas nodes; the Compose tour uses one.

## 2. Wake functions and observe scale-to-zero

**Bruno:** `Tour / 02 Functions`.

```bash
curl -i -X POST "$BASE_URL/wake-function/fibonacci1"
curl -i -X POST "$BASE_URL/wake-functions"
```

Both return `204 No Content` for this configured demo. A wake-up requests activity; it does not wait for a ready application response. A nonexistent function returns `404` for the individual wake route.

**In the UI:** click **Wake up** on a down function or **Wake all functions**. Watch requested replicas rise, followed by ready replicas. Stop invoking `fibonacci1`; its inactivity timeout is 10 seconds, followed by the worker's reconciliation time. Dependencies or running work can keep it awake. Observing the dashboard itself is not a function invocation.

## 3. Call functions synchronously

**Bruno:** `Tour / 02 Functions`; private-access diagnostics are in `Manual`.

```bash
curl -fsS "$BASE_URL/function/fibonacci1/hello/tour"
curl -fsS -X POST "$BASE_URL/function/fibonacci1/fibonacci" \
  -H 'Content-Type: application/json' --data '{"input":10}'
curl -fsS "$BASE_URL/function/fibonacci2/download" -o "/tmp/$TOUR_ID-dog.png"
curl -fsS "$BASE_URL/function/fibonacci3/hello/tour"
curl -fsS -X POST "$BASE_URL/function/fibonacci3/fibonacci-recursive" \
  -H 'Content-Type: application/json' --data '{"input":5}'
```

Expect a greeting, a Fibonacci result (`55` for input `10`), a PNG download and a recursive calculation. Use small inputs: this intentionally simple demo computes Fibonacci recursively. Avoid the expensive `42` input from older examples for introductory requests.

**In the UI:** observe the caller → SlimFaas → function path. Recursive requests also create function-to-function traffic. In native local mode, processes share loopback addresses, so caller attribution cannot reproduce every distinction available between Kubernetes pods.

### Share seven worker slots

Keep using the same `BASE_URL` and dashboard. The standard Local, Compose and Kubernetes demos run this exercise on `fibonacci2`. Its worker advertises **seven** slots against a static ceiling of ten. All gateways share that limit in `Strict` mode.

The demo sets `"HttpDemand": "Static"` in `SlimFaas/Scale` so seven streams and one queued task still request one replica (`ceil(8 / 10)`). This lets you watch the task wait for a slot. To try the default `Auto` mode after the tour, remove that setting. With seven observed slots, sustained demand for eight can then start a second worker.

**In Bruno**, run **Tour → 02 Functions → 11–14** in order. These requests also run automatically as part of the full **Tour**. Request 14 opens seven short streams, enqueues one task and checks the queue while the streams finish. Watch `fibonacci2` in the dashboard for about ten seconds. Let the test finish before trying the same steps with cURL.

**With cURL**, first inspect the two finite streams and a worker error. The chat endpoint simulates an OpenAI-compatible response without an API key or model.

```bash
worker="$BASE_URL/function/fibonacci2"
curl -iN "$worker/tour/events?delay=100"
curl -iN -H 'Content-Type: application/json' --data '{"stream":true}' "$worker/v1/chat/completions?delay=100"
curl -i "$worker/tour/events?status=429"
```

Look for `data: done`, then `data: [DONE]` in the chat response. The last call deliberately returns 429 with the worker's `Retry-After: 3` header.

Now occupy the seven slots. The first stream closes after five seconds and the other six close after nine. Run the block together.

```bash
streams=()
for i in {0..6}; do
  delay=9000
  if [ "$i" = 0 ]; then delay=5000; fi
  curl -fsSN "$worker/tour/events?delay=$delay" &
  streams+=("$!")
done
sleep 1
curl -i -H 'Content-Type: application/json' --data '{"input":10}' "$BASE_URL/async-function/fibonacci2/compute"
sleep 2
curl -fsS "$BASE_URL/metrics" | grep '^slimfaas_function_queue_.*fibonacci2'
sleep 4
curl -fsS "$BASE_URL/metrics" | grep '^slimfaas_function_queue_.*fibonacci2'
wait "${streams[@]}"
curl -fsS "$BASE_URL/data/dead-letters/fibonacci2/quarantine"
```

The async POST returns 202. The first metrics snapshot should show one ready item and zero running or retrying items. When the first stream closes, the queued task can use its slot. The second snapshot should show an empty queue while the other six streams continue. The queue-depth rule still blocks new synchronous calls until depth falls to one. Here `Async.UseMetrics` is `false`, so async delivery shares the capacity limit and skips that rule. See [per-pod admission](functions.md#per-pod-admission) for the other modes.

The final request checks for expired deliveries whose gateway has yet to confirm an outcome. In a clean demo, `Items` is empty. If it contains a previous delivery, check the [quarantine recovery procedure](async-functions.md#recover-an-ambiguous-http-delivery) before retrying it.

### Route streaming inference by KV cache pressure

In **Bruno → Tour → 02 Functions**, run **15 Route inference streams by KV cache**. In the dashboard, open **Views → Scaling** and select `fibonacci2`. Allow about 40 seconds and keep other traffic to this function idle. This step runs in the standard Local, Compose and Kubernetes demos.

The chat worker simulates a model server on a CPU. A large prompt can occupy most of its key/value (KV) cache even with six of its seven request slots free. The sample accepts a cost of 1–100 blocks via `kvBlocks`. Its Prometheus gauge `demo_kv_cache_blocks` sums the costs of live chat streams on that worker. Finishing or disconnecting releases the blocks. Omitting `kvBlocks` keeps the short chat example above at zero cost. No model, GPU or API key is required.

The demo defines `max(demo_kv_cache_blocks)` once in `SlimFaas/Scale`. The admission rule references the trigger by its `MetricName` with `{"ScaleMetric":"demo_kv_cache_blocks","StopAt":80,"ResumeAt":30}`. Each decision evaluates the expression in its own scope.

| Scope | What happens during the long prompt |
| --- | --- |
| [Autoscaling](autoscaling.md) across the function | The highest worker reading reaches 90. With a target of 75 blocks, `ceil(90 / 75)` requests two replicas, the demo maximum. One HTTP request alone would need only one replica. |
| [Admission](functions.md#per-pod-admission) on each worker | At 80 blocks, SlimFaas stops sending **new synchronous calls** to that worker. The original SSE stream stays connected. At 30 blocks or less, the worker can accept calls again if the other rules allow it. |

Bruno waits for two ready workers and sends three overlapping five-block prompts. All three must finish on the second worker while the first stream is still open. After the long stream ends, Bruno checks that the gauge falls to zero and the replica count drops. SlimFaas makes these decisions from scraped values. The demo cost is a simulation input, so it cannot enforce a hard memory limit between scrapes.

**With cURL**, run this block in the same shell as the previous example. The first call warms one worker. The read-only [scaling preview](api-reference.md#scaling-simulation-request) shows the current observations without supplying any overrides.

```bash
worker="$BASE_URL/function/fibonacci2"
chat() {
  curl -fsSiN -H 'Content-Type: application/json' \
    --data '{"model":"demo","stream":true,"messages":[{"role":"user","content":"Hello"}]}' \
    "$worker/v1/chat/completions?kvBlocks=$1&delay=$2"
}

curl -fsS "$worker/hello/inference"
echo
chat 90 30000 &
large=$!
for i in {1..26}; do
  sleep 1
  if curl -fsS -H 'Content-Type: application/json' --data '{"Function":"fibonacci2"}' \
    "$BASE_URL/debug/scaling/simulate" | jq -e '
      .Current | select(.ReadyReplicas == 2) | .Triggers[] |
      select(.Metric == "demo_kv_cache_blocks" and .Value == 90) |
      {Metric, Value, Threshold, RawTarget}'; then
    chat 5 1500
    break
  fi
done
wait "$large"
```

Compare the two `X-Demo-Worker` headers. The IDs should differ, and both streams should end with `data: [DONE]`. If you see only one header, check the second replica's startup in the dashboard and rerun after it has warmed up.

### Understand private access

```bash
curl -i "$BASE_URL/function/fibonacci4/hello/tour"
curl -i -X POST "$BASE_URL/function/fibonacci1/fibonacci4" \
  -H 'Content-Type: application/json' --data '{"input":10}'
```

`fibonacci4` is private. In the Kubernetes demo, the first call reaches it on the private listener and returns `200`. The second calls the public sample `fibonacci1`, which invokes `fibonacci4` through SlimFaas inside the namespace. Native local and Compose use a single listener. There, an external caller gets `404` for the private function and a trusted caller gets `200`. Native processes share loopback addresses.

**Compare the two Kubernetes listeners.** Keep the private port-forward running and open a second terminal for the public one:

```bash
kubectl -n slimfaas-demo port-forward svc/slimfaas-public 30024:5001
```

```bash
curl -i http://127.0.0.1:30024/function/fibonacci1/hello/tour  # 200
curl -i http://127.0.0.1:30024/function/fibonacci4/hello/tour  # 403
```

In Bruno, select **Kubernetes** and run **Manual / 01 Private function** and **Manual / 19 Public listener rejects private function**. Keep `baseUrl` on the private forward for the other chapters.

Port-forwarding checks SlimFaas routing. To exercise the CNI as well, run `bash demo/kubernetes-access-tour.sh "$(kubectl config current-context)" slimfaas-demo`. A pod in another namespace can call the public listener but cannot connect to the private listener. An ordinary pod in the demo namespace can invoke `fibonacci4` through SlimFaas, while direct connections to its Service and pod IP are blocked. The same test checks that another SlimFaas replica can read the SlimData protocol on port 3262 and that both application pods are blocked. [Kubernetes setup and access rules](get-started-kubernetes.md#isolate-public-and-private-function-calls).

Delete the downloaded sample when finished:

```bash
rm -f "/tmp/$TOUR_ID-dog.png"
```

## 4. Queue work, retry and complete callbacks

**Bruno:** `Tour / 03 Async`; failure and callback diagnostics are in `Manual`.

```bash
curl -i -X POST "$BASE_URL/async-function/fibonacci1/fibonacci" \
  -H 'Content-Type: application/json' --data '{"input":10}'

# A small burst to make the queue visible.
for i in $(seq 1 30); do
  curl -fsS -X POST "$BASE_URL/async-function/fibonacci1/compute" \
    -H 'Content-Type: application/json' --data '{"input":10}' > /dev/null &
done
wait
```

The submission returns `202 Accepted` after durable enqueueing. It does not contain the function's computed result. Dispatch follows readiness and concurrency limits; configured retry policies govern failed attempts. Delivery can repeat, so design handlers to tolerate duplicate work.

**In the UI:** watch caller → queue → function traffic and queue counts. Small jobs can finish between dashboard snapshots; keep the page open and repeat the bounded burst if needed. See [Autoscaling](autoscaling.md) for how queue metrics can increase replicas beyond the initial count.

The sample callback handler returns `202` to the worker, then reports completion after approximately ten seconds:

```bash
curl -i -X POST "$BASE_URL/async-function/fibonacci1/computeWithCallback" \
  -H 'Content-Type: application/json' --data '{"input":10}'
```

The function receives `SlimFaas-Element-Id` and calls `/async-function-callback/fibonacci1/{elementId}/success`. Do not invent an element ID or copy an ID from a previous run. The sample's `/operations/.../status` Location is not a SlimFaas API endpoint. Use queue state, function logs and the [callback contract](functions.md) to inspect completion.

To deliberately exercise an error:

```bash
curl -i "$BASE_URL/function/fibonacci1/error"
```

Expect `500` from the demo handler. Async errors and an empty `{}` callback payload deliberately trigger failure/retry behavior; those requests are manual so a normal tour run does not leave retrying work behind.

### Repair and replay a dead letter

This exercise uses a deliberately unavailable dependency in a **sample handler**,
without changing the existing Fibonacci endpoints. A terminal `422` is retained
in the Dead Letter Queue (DLQ). You repair shared state and replay the **same
immutable request**, then verify that its fresh execution actually completed.

> **Trusted demo only:** Public DLQ access exposes retained request bodies and
> permits replay and deletion. Use an isolated local demo or disposable cluster,
> never production. The base demo configurations enable DLQ capture for
> `fibonacci1`, Public management access and both `orders` subscriptions.
> Production DLQ visibility defaults are unchanged. Use runtime **and sample
> images/bundles containing these features**, built from the same checkout;
> older releases or an unrelated `latest` image may not contain the handler.

Start the ordinary [local](get-started-local.md),
[Compose](get-started-docker-compose.md) or
[Kubernetes](get-started-kubernetes.md) demo. No additional feature manifests,
environment switches or sample-handler activation are required. The Fibonacci
application is a demonstration workload and always includes the repair handler.

#### Run the repeatable demonstration

Keep **Live Stream** open before running the demo. In a second terminal:

```bash
export BASE_URL=http://127.0.0.1:30020
# Compose / Kubernetes port-forward: export BASE_URL=http://127.0.0.1:30021
bash demo/smoke-tour.sh
```

The existing smoke tour includes DLQ repair, Stream fan-out and an independent
persistent WebSocket job automatically.
A missing handler, wrong image, inaccessible DLQ or missing consumer is a failure,
not a successful skip.
Run it again to verify repeatability; each invocation gets a fresh `TOUR_ID`
and a new WebSocket worker. Two workers can remain running; explicitly delete
one before a third run, as described in section 10.
Only bounded **reads** are retried, never submissions, repairs, requeues or appends.
The DLQ exercise is independent of Stream subscriptions; follow the separate
[Streams chapter](#9-follow-durable-stream-fan-out) for durable fan-out.

**Bruno:** run **Tour** in order; **03 Async** is included by default.
Run just that folder, or run its requests individually to
pause and inspect the UI between operations:

```bash
cd demo/bruno-slimfaas-demo
bru run "Tour/03 Async" -r --env Local --bail
cd ../..
```

Use `Compose` or `Kubernetes` for those deployments.
Do not run dependent requests in parallel.

#### Follow the DLQ lifecycle

1. **Submit** one JSON order to
   `POST /async-function/fibonacci1/tour/dlq/{TOUR_ID}`. The gateway returns
   `202 Accepted`; that is not application success. With no
   `{TOUR_ID}-dlq-ready` Data Set, the sample returns **422** without retrying it.
2. **Inspect** **Dead Letters → fibonacci1**. Find the entry whose request path
   ends with your run ID, not the first global entry. Open its metadata and body:
   expect `NonRetryableResponse`, status `422`, and the original JSON `orderId`.
   The automation follows bounded metadata pages to identify only that entry.
3. **Repair** the dependency by writing plain text `ready` to
   `POST /data/sets/{TOUR_ID}-dlq-ready?ttl=600000`. This flag is shared through
   SlimData across replicas, not a process-local fail-once counter.
4. **Replay once** with `POST /data/dead-letters/fibonacci1/messages/{Id}/requeue`,
   or the selected entry's replay action. Its `202` receipt contains a fresh
   `ElementId`. Replaying before repairing would create another failure.
5. **Verify success**, not merely an empty DLQ: read
   `GET /data/sets/{TOUR_ID}-dlq-completed` and require that its text equals the
   replay receipt's **new** `ElementId`. The handler writes this marker before
   returning success. The original retained failure must disappear.

The script and Bruno assert the original body, new execution ID and successful
marker. They remove only this run's ready/completion keys, both of which also
expire after **ten minutes**. On a failed run, inspect its captured IDs and logs
before cleanup; never purge an entire function's DLQ to reset a tutorial.
See [DLQ semantics and access controls](async-functions.md#dead-letter-queues).

### Scale from N to M with an async backlog

**Objective:** start with **N = 1 ready replica**, enqueue enough work to exceed its processing capacity, observe **M > N ready replicas**, and watch the queue drain before capacity shrinks again. This demonstrates metric-driven scale-out after wake-up.

**Prerequisites:** use the supplied `fibonacci1` demo and stop other producers. Finish the callback exercise first. Keep **Overview** and the network map open. The longer workload is optional and lives in **Bruno: `Manual / Autoscaling`**; it is excluded from the ordinary `Tour` run.

The existing `SlimFaas/Scale` trigger evaluates:

```promql
max_over_time(slimfaas_function_queue_ready_items{function="fibonacci1"}[30s])
```

Its `MetricType` is `Value`, its threshold is `10`, and the sample allows one in-flight async request per pod, with a function-wide concurrency limit of `10`. These are **configuration values**, not settings applied by the commands below.

Additional ready replicas can increase async processing capacity up to ten simultaneous requests across the function. Keep the per-pod limit appropriate for your application when changing `SlimFaas/NumberParallelRequest` for throughput experiments.

| Tutorial environment | Replica ceiling | Scale-up behavior | Scale-down stabilization |
|---|---|---|---|
| Kubernetes | 10 | At most one additional pod per 10 seconds | 20 seconds, then at most one pod removed per 10 seconds |
| Local, including the precompiled bundle | 10 | At most one additional process per 10 seconds | 20 seconds, then at most one process removed per 10 seconds |
| Docker / Podman Compose | 4 | Default policies: up to 4 pods or 100% per 15 seconds | Default 300-second stabilization |

For this `Value` trigger, the initial recommendation is `ceil(current replicas × metric / 10)`, then bounded by the replica ceiling, policies and stabilization. For example, a metric of `80` with one current replica recommends `8` before those limits. This is not a promise that eight replicas immediately become ready.

```mermaid
flowchart TD
    Start["One ready replica: N = 1"] --> Burst["Submit 800 async requests"]
    Burst --> Queue["Requests accumulate in the durable queue"]
    Queue --> Metric["Queue gauge and 30-second PromQL window"]
    Metric --> Policy["Autoscaler applies threshold, replica ceiling and policies"]
    Policy --> Requested["Requested replicas increase"]
    Requested --> Ready["New replicas become ready: M greater than N"]
    Ready --> Drain["More available workers drain the queue"]
    Drain --> Cooldown["Stop producing; old samples and stabilization expire"]
    Cooldown --> Down["Replicas decrease; idle scale-to-zero can follow"]
```

#### Run the complete experiment

From the repository root or an updated local bundle:

```bash
BASE_URL="$BASE_URL" REQUESTS=800 CONCURRENCY=16 bash demo/async-scale-tour.sh
```

The script waits for readiness and an empty queue with exactly one ready/requested replica, then submits **800** requests to `/async-function/fibonacci1/compute` using **16** producers. The demo handler waits about **100 ms**; the input is intentionally small and does not create expensive Fibonacci computations. Every submission must return `202`; failed submissions are reported and are never retried automatically.

The script samples the same SSE state used by the dashboard and prints `Submitted`, `Requested`, `Ready` and `Queue`. It requires both requested and ready replica counts to rise above one, waits for the queue to drain, and then waits for capacity to return to one or zero. Allow a few minutes in Local/Kubernetes; Compose's default scale-down stabilization can add approximately five minutes. The script reads that configured window when choosing its waiting deadline.

Under load, a two-second SSE connection can close before its first complete state arrives. Both tour scripts request status-only snapshots with `?activity=false`, select the `state` event, retry these read-only observations for up to 15 seconds and report a missing snapshot explicitly. The browser's Traffic stream remains available independently. Accepted async submissions are never replayed by this observation retry.

**In the UI:** follow these changes in order:

1. `fibonacci1` has one requested and one ready replica before load.
2. Caller → queue traffic increases and the queue length grows.
3. Requested replicas increase first; new pods/processes appear and then become ready. Ready replicas above one are the evidence of `N → M`.
4. More queue → function activity appears and the backlog falls. Readiness can lag the requested count while images are pulled or processes start.
5. After submissions stop, the queue reaches zero. The `max_over_time(...[30s])` sample window can still report earlier pressure, so replicas can briefly continue to increase after the queue drains. That window and stabilization then delay scale-down. Dependencies or running jobs can keep a replica awake.

The **Queue** column counts available, running and retry-waiting items together. The trigger uses only **ready-to-dispatch** queue items, so the displayed queue length and PromQL value need not match. SSE snapshots and metric samples can also arrive at different times. The script checks observed state; it does not force replica counts or change annotations.

#### Inspect the trigger while requests are running

In a second terminal:

```bash
curl -fsS "$BASE_URL/status-function/fibonacci1" | jq '{Name, NumberRequested, NumberReady}'
curl -fsS -X POST "$BASE_URL/debug/promql/eval" \
  -H 'Content-Type: application/json' \
  --data '{"Query":"max_over_time(slimfaas_function_queue_ready_items{function=\"fibonacci1\"}[30s])","Deployment":"fibonacci1"}' | jq .
```

The function status route reports replica counts. The PromQL response's `value` is the sampled queue metric, not a replica count. Use the dashboard's function details or the SSE state to inspect `Scale` and concurrency configuration. See [Autoscaling](autoscaling.md) for the full policy calculation and metric debugging.

#### Run the burst yourself with cURL or Bruno

To submit the same workload manually, first wake `fibonacci1`, wait for one ready/requested replica and an empty queue in the UI, then run:

```bash
export BASE_URL
seq 1 800 | xargs -P 16 -I '{}' curl -sS --max-time 15 -o /dev/null \
  -w '%{http_code}\n' -X POST "$BASE_URL/async-function/fibonacci1/compute" \
  -H 'Content-Type: application/json' --data '{"input":10}'
```

Each printed line should be `202`. Unlike the complete script, this short command only submits work; observe replicas and queue completion in the UI. `CONCURRENCY` is the number of producers sending HTTP requests, not the number of replicas or function workers.

In Bruno, run **`Manual / Autoscaling`** in order. The baseline request keeps one replica awake while earlier metrics expire. The burst request submits the same 800 calls, the observation request polls until more than one replica is ready, and the final request waits for queue drain and scale-down. The burst's script contains additional HTTP calls; allow the collection's scripts to run. Do not run these requests concurrently with the cURL workload.

```bash
# From demo/bruno-slimfaas-demo, with the optional Bruno CLI installed:
bru run Manual/Autoscaling -r --env Local --bail
```

**Cleanup:** the successful handler creates no stored data or jobs. Let accepted work complete and leave SlimFaas running while the queue drains. Ctrl+C stops new submissions, but already accepted async work remains durable; restarting SlimFaas can resume it. There is no public queue-purge operation in this exercise. Do not reset shared state to cancel the test.

**If scale-out does not appear:** check that the queue trigger is configured, its threshold is positive, `ReplicaMax > 1`, and metrics are being collected. An extremely short burst may finish before a metric sample; the supplied script uses 800 requests for this reason. If requested replicas increase but ready replicas do not, inspect process logs or pod/container startup failures and available resources. The test deliberately fails when it cannot observe scale-out, queue drain or scale-down before its deadlines.

## 5. Publish an event

**Bruno:** `Tour / 04 Events`.

Wake subscribers first and wait until `fibonacci3` and `fibonacci4` are ready in the UI:

```bash
curl -i -X POST "$BASE_URL/wake-function/fibonacci3"
curl -i -X POST "$BASE_URL/wake-function/fibonacci4"
curl -fsS "$BASE_URL/function/fibonacci3/hello/subscriber"
curl -i -X POST "$BASE_URL/publish-event/fibo-public/fibonacci" \
  -H 'Content-Type: application/json' --data '{"input":10}'
```

The publication returns `204`. Both functions subscribe to `fibo-public`; `fibonacci4` explicitly makes this subscription public even though the function itself is private.

**In the UI:** observe fan-out to ready subscriber replicas. HTTP events do not durably queue for sleeping replicas and do not wake them. `204` is not a guarantee that every subscriber processed the event successfully. See [Events](events.md) for delivery and visibility details.

## 6. Run jobs and manage schedules

**Bruno:** `Tour / 05 Jobs`.

```bash
JOB_ID=$(curl -fsS -X POST "$BASE_URL/job/fibonacci" \
  -H 'Content-Type: application/json' --data '{"Args":["10"]}' | jq -r .Id)
curl -fsS "$BASE_URL/job/fibonacci" | jq .
curl -fsS "$BASE_URL/jobs/status" | jq .
curl -fsS "$BASE_URL/status-jobs" | jq .
```

Job creation returns `202` and `{"Id":"..."}`. The two status URLs are aliases. Listing `/job/fibonacci` shows executions; the dashboard status routes describe configurations and running work.

**In the UI:** find the configuration in **Overview → Jobs** and watch the running count. A small job can finish before the next snapshot, especially with the demo's short retention. Run it again while watching, or inspect execution logs. CLI Fibonacci jobs only calculate and print a result; they do not send HTTP traffic themselves.

Create and list a dynamic cron schedule:

```bash
SCHEDULE_ID=$(curl -fsS -X POST "$BASE_URL/job-schedules/fibonacci" \
  -H 'Content-Type: application/json' \
  --data '{"Schedule":"*/1 * * * *","Args":["10"]}' | jq -r .Id)
curl -fsS "$BASE_URL/job-schedules/fibonacci" | jq .
```

Creation returns `201`. Leave the UI open across a minute boundary to observe an execution. The list endpoint returns dynamic schedules; configured annotation schedules can also appear in dashboard configuration. See [Jobs](jobs.md) for cron interpretation and scheduling details.

Clean up using only the IDs captured above:

```bash
curl -i -X DELETE "$BASE_URL/job-schedules/fibonacci/$SCHEDULE_ID"
curl -i -X DELETE "$BASE_URL/job/fibonacci/$JOB_ID"
```

Schedule deletion returns `204`. Job deletion returns `200` when found, or `404` if the short-lived execution has already been removed. `PUT` and `PATCH` on either collection are explicitly rejected with `405`.

## 7. Store values, counters, hashsets and files

**Bruno:** `Tour / 06 Data` and `Tour / 08 Cleanup`.

These APIs use raw request bytes. Sets and hashsets have a 1 MiB payload limit; use files for larger artifacts. The tour makes sets/files public in all three demos. The current hashset endpoints do not apply the sets/files visibility filter; do not assume that setting protects hashsets.

### Reading after a write

The entrypoint can route consecutive requests to different nodes. On a newly started cluster, a follower can briefly return `404` for a just-created ID, or still show a just-deleted value. Retry the read with a deadline; do not blindly repeat writes, increments or job submissions. The terminal smoke test and Bruno read assertions allow up to ten seconds for visibility. Bruno keeps the original HTTP response visible while its assertion polls for the expected state. Persistent `404` responses still require checking the ID, TTL and access configuration.

### Values and expiration

```bash
curl -fsS -X POST "$BASE_URL/data/sets/$TOUR_ID-value?ttl=60000" \
  -H 'Content-Type: application/json' --data-binary '{"step":"discover"}'
curl -fsS "$BASE_URL/data/sets/$TOUR_ID-value"
curl -fsS "$BASE_URL/data/sets" | jq .

# Omitting an ID lets the server generate one (JSON string response).
SET_ID=$(curl -fsS -X POST "$BASE_URL/data/sets" --data-binary 'hello' | jq -r .)
curl -fsS -X DELETE "$BASE_URL/data/sets/$SET_ID"
```

TTL is in **milliseconds**. After the 60-second TTL, reading the first key returns `404`. The smoke script verifies expiration by polling with a deadline.

### Atomic counters

```bash
curl -fsS -X POST "$BASE_URL/data/sets/$TOUR_ID-count/incr"
curl -fsS -X POST "$BASE_URL/data/sets/$TOUR_ID-count/incrby?by=10"
curl -fsS -X POST "$BASE_URL/data/sets/$TOUR_ID-count/decr"
curl -fsS -X POST "$BASE_URL/data/sets/$TOUR_ID-count/decrby?by=2"
curl -fsS -X POST "$BASE_URL/data/sets/$TOUR_ID-decimal/incrbyfloat?by=1.25"
```

Expect `1`, `11`, `10`, `8`, and `1.25`. Missing keys start at zero; each mutation is applied atomically in SlimData. Invalid numeric contents return `409`; missing `by` or invalid numeric TTL returns `400`.

### Hashsets

```bash
HASH_ID=$(curl -fsS -X POST "$BASE_URL/data/hashsets?ttl=60000" \
  --data-binary 'hashset sample' | jq -r .)
curl -fsS "$BASE_URL/data/hashsets/$HASH_ID"
curl -fsS "$BASE_URL/data/hashsets" | jq .
```

This HTTP API stores a single raw `value` field under the hashset ID. It does not expose arbitrary Redis hash-field commands. Its create response is a JSON string; the read returns the original bytes.

### Files

```bash
FILE_ID=$(curl -fsS -X POST "$BASE_URL/data/files?ttl=60000" \
  -H 'Content-Type: text/plain' -H 'Content-Disposition: attachment; filename="hello.txt"' \
  --data-binary @demo/bruno-slimfaas-demo/fixtures/hello.txt)
curl -fsS "$BASE_URL/data/files/$FILE_ID" -o "/tmp/$TOUR_ID-file.txt"
cmp demo/bruno-slimfaas-demo/fixtures/hello.txt "/tmp/$TOUR_ID-file.txt"
curl -fsS "$BASE_URL/data/files" | jq .
```

Files return a **plain text ID**, not a JSON string. Downloads preserve the stored media type and filename. Metadata is replicated through SlimData; file contents are stored on disk and pulled from peers when needed.

**In the UI:** **Views → Data** lists Sets and Files metadata, including keys, TTL and file sizes. Use the read, list and download responses to verify stored contents; use node status and metrics to investigate cluster behavior.

Cleanup:

```bash
curl -fsS -X DELETE "$BASE_URL/data/sets/$TOUR_ID-value"
curl -fsS -X DELETE "$BASE_URL/data/sets/$TOUR_ID-count"
curl -fsS -X DELETE "$BASE_URL/data/sets/$TOUR_ID-decimal"
curl -fsS -X DELETE "$BASE_URL/data/hashsets/$HASH_ID"
curl -fsS -X DELETE "$BASE_URL/data/files/$FILE_ID"
rm -f "/tmp/$TOUR_ID-file.txt"
```

Data deletions return `204`. TTL expiration can make a later read return `404` even before you run cleanup.

## 8. Inspect metrics and live updates

**Bruno:** `Tour / 07 Diagnostics`; the stream is in `Manual`.

```bash
curl -fsS "$BASE_URL/metrics"
curl -fsS "$BASE_URL/debug/store" | jq .
curl -i -X POST "$BASE_URL/debug/promql/eval" \
  -H 'Content-Type: application/json' --data '{"Query":"1 + 1"}'
```

The metrics endpoint returns Prometheus text. The debug store shows registered metrics and stored samples. The scalar query is a reproducible evaluator check; it returns a JSON result of `2`. For actual scaling data, try the queue query from [Autoscaling](autoscaling.md). The first query registers metrics for collection, so a time-series query can initially return `400` because no samples are available yet.

Inspect the same stream the dashboard consumes:

```bash
curl -N --max-time 5 "$BASE_URL/status-functions-stream"
```

Expect `text/event-stream` with `state` events and live `activity` or `activity_batch` events while requests run. The deliberate five-second cutoff makes cURL exit with code `28`; this is expected for this command, not a failed server response. The browser reconnects automatically.

## 9. Follow durable Stream fan-out

The base demo subscribes **fibonacci1** and **fibonacci2** to the Public
`orders` Stream with identical retention. Use **Bruno: Tour / 09 Streams**, independently of the Async/DLQ exercise.
The shell smoke tour includes the same checks. Run:

```bash
cd demo/bruno-slimfaas-demo
bru run "Tour/09 Streams" -r --env Local --bail
cd ../..
```

The steps demonstrate the following:

1. **Wait for both active subscriptions** in
   `GET /data/streams/orders/functions` before publishing. A new subscription
   starts at the committed tail, so creating it afterwards cannot prove fan-out.
2. **Publish once** to `POST /publish-stream/orders/compute` with a small JSON
   order containing this run's ID. A `202` response and `MessageId` prove durable
   append, **not consumer success**.
3. **Observe both consumers independently**. For the returned message's sequence
   (the numeric suffix after `_`), require **each** function's
   `AcknowledgedThrough` to reach it. Inspect the two rows separately: a healthy
   first consumer must not hide a second consumer's lag or failure.
4. **Inspect retained history after ACK** at
   `GET /data/streams/orders/messages/{MessageId}/body`. It must still contain
   the original order. History/metadata reads are passive: they do not reserve
   messages, ACK work or move consumption cursors.

**In the UI:** open **Streams → orders** to compare independent progress and
retained history. Select the message and preview its body. In the live Traffic
map, watch **SlimFaas → orders → fibonacci1 / fibonacci2**, followed by ACK traffic.
Select the Stream actor, isolate it if desired, slow animations and inspect the
event journal **after deliveries and ACKs arrive**, not immediately after append.
These are live best-effort visual events, not a durable audit log or measured
latency; use per-function progress/API state as the completion evidence.

![Durable Stream history and independent consumer progress](images/dashboard/streams-history.png)

The existing [Stream dashboard gallery](streams.md#dashboard-gallery) shows the related
screens. Cleanup deliberately preserves the shared `orders` Stream, its
subscriptions, and other runs' messages. ACK does **not** delete retained history;
the demo's 24-hour/100,000-message retention policy eventually removes it.
The [Streams reference](streams.md) explains retention gaps, retries and callbacks.

Publication and ACK observation are separate Bruno requests: the publication
returns the receipt without waiting for either function. Continue with
[the WebSocket job](#10-run-an-independent-websocket-job) to use the same
Stream contract over an outbound consumer connection.

### Broadcast to two ready replicas

The fifth request in **Tour / 09 Streams** sends a single publication to both
ready replicas of `fibonacci3`. Bruno wakes the function without calling a
handler and waits for both replicas to be ready before publishing. In **Live
Stream**, follow `replica-check` to each replica and the acknowledgements back
to the stream. Both deliveries share one `MessageId`.

For a shell run, set `BASE_URL` to your demo URL and use Bash, curl and jq.

```bash
(
  set -euo pipefail
  wait_for() {
    for _ in {1..90}; do
      if curl -fsS --max-time 5 "$BASE_URL$1" | jq -e "$2"; then return 0; fi
      sleep 1
    done
    return 1
  }
  curl -fsS -X POST "$BASE_URL/wake-function/fibonacci3"
  wait_for /status-function/fibonacci3 '.NumberReady == 2'
  for stream in replica-check agent-responses; do
    wait_for "/data/streams/$stream/functions/fibonacci3" '.Active'
    id=$(curl -fsS "$BASE_URL/publish-stream/$stream/compute" \
      -H 'Content-Type: application/json' --data '{"iterations":1}' | jq -er .MessageId)
    required=1
    if [[ $stream == replica-check ]]; then required=2; fi
    wait_for "/data/streams/$stream/messages/$id/deliveries" \
      ".Items | select(length == 2 and all(.[]; .Outcome == \"Acknowledged\")
        and ([.[] | select(.State == \"Acknowledged\")] | length >= $required))"
  done
)
```

In **Streams**, open each returned message. `replica-check` uses `BroadcastAll`
so both replicas should acknowledge it. `agent-responses` uses `BroadcastAny`
so the first success completes the function's work. The other target may still
be running, may finish independently or may be skipped. See [delivery modes](streams.md#delivery-modes)
for retries, callbacks and replica replacement.

## 10. Run an independent WebSocket job

The base native, bundled, Compose and Kubernetes demos include **fibonacci-ws**,
using the existing FibonacciBatch executable's `--ws-mode`. It has **no DependsOn**:
it connects outbound to SlimFaas instead of exposing an HTTP server or waiting
for a Fibonacci HTTP function. Callers use the normal function/async/Stream/event APIs.

This **one job** opens **one WebSocket connection**. The native demo targets
node `30022`; Kubernetes targets `slimfaas-1`, and Compose uses its single node.
Requests may arrive at any node: a Raft-backed directory discovers the owner,
and sync/async/event delivery relays directly to it. Streams remain consumed by
the owning node. `SLIMFAAS_WS_URL` supplies the address; multiple URLs remain
optional, not a correctness workaround. Registration proof is written after
the configured client has successfully registered.

The normal shell tour and Bruno **Tour / 10 WebSocket job** create a **new
persistent job for every invocation**, with a unique virtual function name and
dedicated Public Stream. They never reuse an older worker or automatically stop
it after the assertions:

```bash
cd demo/bruno-slimfaas-demo
bru run "Tour/10 WebSocket job" -r --env Local --bail
cd ../..
```

Use `Compose` or `Kubernetes` for those deployments. The job uses internal
service addresses; no additional host WebSocket port-forward is needed.
Run only one producer/tour at a time.

### Follow the worker in the UI

Keep **Overview** and **Live Stream** open:

1. Check **fibonacci-ws** capacity with `GET /status-jobs`. The base limit is
   **two running jobs**. Automation refuses a full configuration before
   submitting. A concurrent creator can still consume the last slot; bounded
   registration observation reports the accepted job ID instead of resubmitting.
2. Create the job once. A manual equivalent is:

   ```bash
   WS_FUNCTION="ws-tour-$(date +%s)-$$"
   WS_STREAM="$WS_FUNCTION-events"
   JOB_ID=$(curl -fsS -X POST "$BASE_URL/job/fibonacci-ws" \
     -H 'Content-Type: application/json' \
     --data "{\"Args\":[\"--ws-mode\",\"--function-name\",\"$WS_FUNCTION\",\"--subscribe-stream\",\"Public:$WS_STREAM\",\"--subscribe\",\"Public:$WS_STREAM\",\"--registration-key\",\"$WS_FUNCTION-ready\"],\"DependsOn\":[],\"BackoffLimit\":0}" | jq -er '.Id')
   printf 'Retained job=%s function=%s stream=%s\n' "$JOB_ID" "$WS_FUNCTION" "$WS_STREAM"
   ```

   Wait for `GET /data/sets/$WS_FUNCTION-ready` to identify this function and
   all registered connection IDs, for the exact new function to show a ready WebSocket replica, and for its
   Stream subscription to be Active **before publishing**. The left-side
   **fibonacci-ws ← job:fibonacci-ws ← SlimFaas** path shows job admission and
   dequeue; its empty queue stays visible after startup. The virtual function
   appears on the function side of the map.
3. **Synchronous:** call the worker through SlimFaas:

   ```bash
   curl -i -X POST "$BASE_URL/function/$WS_FUNCTION/tour/ws/$WS_FUNCTION/sync" \
     -H 'Content-Type: application/json' \
     --data "{\"input\":10,\"nonce\":\"$WS_FUNCTION-sync\"}"
   ```

   Expect `200`, the exact worker name/nonce, result **55** and a correlation
   identity. Request and response traverse the existing WebSocket connection.
4. **Asynchronous:** submit once:

   ```bash
   curl -i -X POST "$BASE_URL/async-function/$WS_FUNCTION/tour/ws/$WS_FUNCTION/async" \
     -H 'Content-Type: application/json' \
     --data "{\"input\":10,\"nonce\":\"$WS_FUNCTION-async\"}"
   curl -i "$BASE_URL/data/sets/$WS_FUNCTION-async"
   ```

   `202` is acceptance only. The proof must contain the exact
   `Slimfaas-Element-Id` response header, worker name, nonce and result **55**.
   The worker commits this shared proof before returning success; the terminal
   tour also waits for the function queue to drain after the real SDK callback.
5. **Stream:** publish only after the subscription is Active:

   ```bash
   curl -i -X POST "$BASE_URL/publish-stream/$WS_STREAM/tour/ws/$WS_FUNCTION/stream" \
     -H 'Content-Type: application/json' \
     --data "{\"input\":10,\"nonce\":\"$WS_FUNCTION-stream\"}"
   curl -i "$BASE_URL/data/sets/$WS_FUNCTION-stream"
   ```

   Require a matching worker proof with the returned `MessageId`, Stream name,
   nonce, computation and actual delivery ID. Then require this function's
   `AcknowledgedThrough` to reach that message sequence. Open **Streams → your
   Stream** and preview the retained body after ACK. Watch **SlimFaas → Stream →
   virtual function**, followed by ACK traffic; live markers are best-effort
   observations, not the completion assertion.

6. **Event:** publish once and inspect the worker's computation proof:

   ```bash
   curl -i -X POST "$BASE_URL/publish-event/$WS_STREAM/tour/ws/$WS_FUNCTION/event" \
     -H 'Content-Type: application/json' \
     --data "{\"input\":10,\"nonce\":\"$WS_FUNCTION-event\"}"
   curl -i "$BASE_URL/data/sets/$WS_FUNCTION-event"
   ```

   Require the exact function/nonce and result **55**. Event `204` is acceptance
   only: unlike Streams, events are best effort and have no durable retries.

In the native demo, repeat calls through `http://127.0.0.1:30021`,
`http://127.0.0.1:30022` and `http://127.0.0.1:30023` to verify that ingress does
not need its own WebSocket connection. See [routing and failure semantics](clients.md#multi-node-routing-and-failure-semantics).

The following captures show the three-node native demo, including worker
registration, sync/async calls and its dedicated Stream. Moving job admission/dequeue,
Stream delivery and ACK markers are verified separately from the processing assertions.

![Persistent WebSocket worker and left-side job queues in the live map](images/dashboard/traffic-websocket-job.png)

![Dedicated Stream history and acknowledged WebSocket consumer](images/dashboard/streams-websocket-job.png)

### Persistence, repeatability and manual cleanup

After successful assertions, automation deletes **only the four proof keys**
(`-ready`, `-async`, `-stream`, `-event`),
which also expire after ten minutes. The job remains **Running**, its WebSocket
function stays connected, and its Stream/history remain available. A second run
creates a distinct worker and Stream; a third fails capacity until a previous
job is explicitly deleted. IDs are printed even if a later check fails; inspect
job logs and retained state before further mutations.

When finished, use the IDs printed by that run:

```bash
curl -i -X DELETE "$BASE_URL/job/fibonacci-ws/$JOB_ID"
# Wait for this worker's WebSocket connection to disappear, then remove its history.
curl -i -X DELETE "$BASE_URL/data/streams/$WS_STREAM"
```

Never delete another run's job or the shared `orders` Stream. Finished-job TTL
does not terminate a running worker. Stopping the native launcher shuts down its
managed processes; restarting preserves durable state. The base demo continues
to include the repair handler and Public DLQ/Stream dashboards without overlays.
Use the Private/off production defaults in deployments outside this trusted demo;
changing visibility does not purge retained records.

## Continue with your application

Use the [API Reference](api-reference.md) to look up all routes, [How It Works](how-it-works.md) to understand their execution, and [UI reference](user-interface.md) for dashboard settings. Add [WebSocket clients](clients.md), [Kafka](kafka.md) or [Planet Saver](planet-saver.md) as needed. Stop the environment using the cleanup section of your installation guide.

## Follow the live dashboard

Open **Live Stream** while running the job-to-function exercises. Search for a job execution and select it to focus its path through SlimFaas, queues and functions. Zoom out to see workload groups, or pause and inspect the event journal.

During the data exercises, select **Set** or **Files** on the map and search for your `TOUR_ID` prefix. The Sets and Files views show keys and TTL, with document sizes for Files. Watch the countdown, create another entry to see its highlight, and return to the first page if a new key sorts before the current cursor. Values and document contents remain accessible through the API exercises, not the dashboard.

## Explain replicas, the leader and background wake-ups

In **Live Stream**, select `fibonacci1` and choose **Show replicas**. Send synchronous or asynchronous requests from the earlier exercises: arrival rings identify the replica selected by SlimFaas. Queued messages start from the queue when dispatched; the technical dequeue and outbound records share one animation. Publications still fan out to their individual recipients. These animations illustrate routing, not measured request latency.

The green **Leader** badge identifies the Raft leader; another node receives it after a leader change is observed. Select a replica, retained job execution or SlimFaas node to see its details and live logs together. Filter text with **Find in logs** to highlight matching text in yellow, or pause scrolling to inspect output. Log access is enabled explicitly in the demo configurations. Native nodes default to `cluster.nodeLogLevel: Error`, so an empty node log is expected when no errors occur; use `Information` in an overlay for a more verbose exercise.

`fibonacci2` can wake even when you call only `fibonacci1`: the default native source manifest schedules **`fibonacci5` every two minutes** (`*/2 * * * *`), and this job depends on **both `fibonacci1` and `fibonacci2`**. Pending/running jobs keep their dependencies awake. The React demo also wakes `fibonacci2` when its optional `?planetsaver=true` mode is enabled; **Wake all functions** wakes it too. The dependency from `fibonacci2` to `fibonacci1` does not imply the reverse direction. The precompiled bundle disables automatic sample schedules; the tour creates its own dynamic schedule.
