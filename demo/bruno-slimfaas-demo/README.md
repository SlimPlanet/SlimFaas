# SlimFaas guided tour for Bruno

Open this directory as a collection, select Local, Kubernetes or Compose, then run **Tour** in order. Set up the matching demo first: https://slimfaas.dev/get-started. Follow the UI observations at https://slimfaas.dev/guided-tour.

For Kubernetes, keep `kubectl -n slimfaas-demo port-forward svc/slimfaas-private 30021:5000` running for the whole **Tour**. To compare private and public access, also forward `svc/slimfaas-public 30024:5001` in a second terminal and run **Manual / 01** and **Manual / 19**. The private Service returns 200 and the public Service returns 403 for the same private path. For the pod-to-pod NetworkPolicy checks, run `bash demo/kubernetes-access-tour.sh "$(kubectl config current-context)" slimfaas-demo` from the repository root.

```bash
bru run Tour -r --env Local
```

**Tour / 02 Functions / 11–14** exercises [per-pod admission](https://slimfaas.dev/guided-tour#share-seven-worker-slots) on `fibonacci2` in all three environments. The SSE and simulated chat responses close automatically. Request 13 expects the worker's 429. Request 14 uses the test script to open seven finite streams and enqueue one task, then verifies that it waits and drains as a slot opens. It also reads the quarantine page for unresolved deliveries. The tour never replays an ambiguous request. Allow about ten seconds and keep other `fibonacci2` traffic idle during this step.

**Tour / 02 Functions / 15** demonstrates [streaming inference under KV cache pressure](https://slimfaas.dev/guided-tour#route-streaming-inference-by-kv-cache-pressure). Watch `fibonacci2` in **Views → Scaling**. A simulated 90-block prompt triggers a second worker. The test compares `X-Demo-Worker` headers on three shorter SSE calls, checks that the first stream stays open and waits for scale-down. Allow about 40 seconds with no other `fibonacci2` traffic. This step runs automatically in all three environments and requires no GPU or API key.

**Tour / 03 Async** includes DLQ repair and runs by default with the rest of the tour.
The standard demo already includes DLQ capture and both Stream subscribers.
To run only that folder:

```bash
bru run "Tour/03 Async" -r --env Local --bail
bru run "Tour/09 Streams" -r --env Local --bail
```

Use Compose or Kubernetes instead of Local for those deployments. Run in sequence,
not parallel, with scripts enabled. Each run creates a fresh `durableId`, locates
only its own retained 422 across metadata pages, repairs its shared dependency,
requeues once and verifies the new execution ID. The Async folder has no Stream
prerequisite. **Tour / 09 Streams** initializes its own `streamTourId`, waits for
both subscriptions, publishes once and returns a **202** receipt without waiting
for consumers. A separate request checks both independent ACKs, followed by a
retained-body read. Cleanup removes only two DLQ run-scoped keys; `orders`
history stays until retention. If a run fails, stop and inspect before rerunning
individual mutations. Old images or missing demo configuration are errors,
not skipped exercises. Public DLQ management exposes retained bodies, replay
and deletion; use an isolated trusted demo.

**Tour / 10 WebSocket job** creates a NEW persistent, dependency-free
`fibonacci-ws` execution, unique virtual function and dedicated Stream on each run.
It verifies sync computation, async execution identity/processing proof, exact
Stream ACK and retained body, then deletes only the three ten-minute proof keys.
In multi-node demos the one job registers an identical client on each node,
and automation waits for all registration identities before invoking it.
The job stays connected until manually deleted. Capacity is two in the base
demos; a third run fails before submission until explicit cleanup. Retained
job/function/Stream IDs and cleanup routes are printed in the console.

```bash
bru run "Tour/10 WebSocket job" -r --env Local --bail
```

This in-demo worker uses the internal WebSocket service address, including in
Compose and Kubernetes; it does not need an extra host port-forward.

The Tour folder uses runtime variables, captures IDs from responses and deletes only the resources it creates, except the intentionally persistent WebSocket job and Stream. Read assertions poll transient follower visibility for at most ten seconds, leaving the original response visible. Writes are never retried automatically. Run the whole folder again for a fresh run. A failed run may leave resources until their TTL; inspect captured IDs before manual cleanup. No environment secrets are required. The fixture is `fixtures/hello.txt`, relative to the collection root.

**Manual** requests must be run individually: SSE stays open until cancelled; callbacks require a real outstanding element ID; error requests can leave retries in queues. Native local callers can be classified as trusted because they share loopback addresses. The WebSocket HTTP request only demonstrates the upgrade requirement; use the official clients to establish a full session. For Kubernetes, port-forward port 5003 separately when using WebSocket clients; the core Compose tour does not publish it.

The automated schedule uses an annual cron expression and is deleted immediately. Use the every-minute schedule in the written guide to observe cron execution interactively. The Tour includes callback submission; the terminal smoke test additionally polls for queue completion and TTL expiry.

For a longer autoscaling experiment, run **Manual / Autoscaling** in order on a dedicated tutorial demo with no other producers. It establishes one ready replica, submits 800 async calls using 16 producers, asserts growth to more than one ready replica, then waits for queue drain and scale-down. Keep the dashboard open. The burst's test script sends 799 additional requests after the visible request; allow scripts to run. A failed submission is not retried automatically. Accepted work must drain, even after cancellation. Compose's default stabilization adds approximately five minutes.

```bash
bru run Manual/Autoscaling -r --env Local --bail
```

This folder is deliberately excluded from `Tour`. For continuous console observations alongside the UI, use `bash demo/async-scale-tour.sh` from the repository root or an updated local bundle. Follow https://slimfaas.dev/guided-tour#scale-from-n-to-m-with-an-async-backlog.

This collection replaces `demo/bruno-slimfaas-demo.json` and the nonportable personal paths in the supplied archive. Downloadable ZIPs are generated by the site build from these files.
