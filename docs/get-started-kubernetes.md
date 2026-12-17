# Get Started with Kubernetes

Deploy a persistent three-node SlimFaas cluster and example workloads, then explore them through the SlimFaas dashboard on your computer.

## Before you start

You need Git, kubectl, a running Kubernetes cluster, and permission to create resources in a demonstration namespace. Choose a CNI that enforces Kubernetes NetworkPolicy (for example Cilium) and a **default StorageClass** capable of provisioning ReadWriteOnce volumes. A cluster that accepts policy objects without enforcing them will still allow direct connections. SlimFaas requests a 2 GiB data volume and a 1 GiB backup volume per replica; the MySQL dependency also needs storage.

```bash
kubectl config current-context
kubectl get nodes
kubectl get storageclass
git clone https://github.com/SlimPlanet/SlimFaas.git
cd SlimFaas
```

All commands below run from the repository root. Check the selected context before applying the demo.

When the SlimFaas pod has sidecars with declared TCP ports, declare the configured
Raft TCP port on exactly one container: the SlimFaas runtime. SlimFaas opens that
container's HTTP/WebSocket ports and leaves sidecar listeners alone. For example,
keep `5000`, `5001`, `5003` and `3262` on the runtime container, and a monitoring sidecar's
port on the sidecar. A custom `SlimFaas__BaseSlimDataUrl` selects its corresponding
Raft port. Ambiguous ownership is rejected rather than binding another container's
ports. Namespace RBAC must allow listing Services as well as Pods so peer service
names can be discovered; the supplied service account grants both.

The four Fibonacci workloads declare port `5002` first so SlimFaas selects it for function calls. The default `Auto` mode detects cleartext HTTP/2 (h2c) there. The pods keep HTTP/1.1 on port `5000` for Kubernetes probes, metrics and existing Services. The `fibonacci-listeners` ConfigMap sets `ASPNETCORE_HTTP_PORTS` for both ports. The Fibonacci sample uses `Fibonacci__H2cPort` to select the internal HTTP/2 port. With NetworkPolicy enforcement, only SlimFaas pods in the same namespace can reach port `5002`. The private `fibonacci4` workload also limits port `5000` to SlimFaas pods. These demo connections use cleartext inside a trusted namespace. Use encrypted transport when crossing trust boundaries.

Function routing follows the exact Pod → ReplicaSet → Deployment controller names
and UIDs, or the direct StatefulSet controller. Names such as `api` and `api-admin`
stay isolated during rolling updates. Grant `get` and `list` on `apps/replicasets`
as in the supplied Role. A failed ownership LIST preserves the previous inventory;
an unverified owner is never matched by a name prefix.

The base manifests include [DLQ repair and durable Streams](guided-tour.md#repair-and-replay-a-dead-letter):
`fibonacci1` captures terminal failures, both first functions subscribe to `orders`,
and `fibonacci3` demonstrates [both broadcast modes](guided-tour.md#broadcast-to-two-ready-replicas).
DLQ and Stream management are Public. The base job configuration also includes the
[independent persistent WebSocket worker](guided-tour.md#10-run-an-independent-websocket-job),
using the in-cluster HTTP/WebSocket service addresses. Its job configuration supplies CPU and memory requests and limits and has no function dependencies.
Every tour creates a new worker; explicitly delete a previous job before a third run.
Use a disposable cluster or isolated trusted namespace,
with compatible runtime/sample images from the same checkout. No extra patches or
activation flags are needed. Public access permits retained-body inspection, replay
and deletion; do not expose this demo to untrusted users.

## Deploy the demo

The MySQL demo uses MySQL 8.4 LTS. If you reuse a volume from the MySQL 8.0
demo, back it up and review the [MySQL upgrade prerequisites](https://dev.mysql.com/doc/refman/8.4/en/upgrade-prerequisites.html)
before applying the StatefulSet.

```bash
kubectl apply -f demo/service-account-slimfaas.yml
kubectl apply -f demo/deployment-slimfaas.yml
kubectl apply -f demo/deployment-mysql.yml
kubectl apply -f demo/deployment-functions.yml
kubectl apply -f demo/deployment-cron.yaml
kubectl -n slimfaas-demo rollout status statefulset/slimfaas --timeout=300s
kubectl -n slimfaas-demo get pods,pvc,networkpolicy
```

> **Note — Kubernetes watch:** SlimFaas keeps its view of the cluster up to date
> through Kubernetes **watch** streams on pods, deployments, statefulsets, jobs and
> cronjobs (the `watch` verb granted by `demo/service-account-slimfaas.yml` is
> required). Synchronization is event-driven: full LIST calls only run when
> something actually changed, with a periodic safety-net resync. The design — and
> how it stays Native AOT compatible without the client's `Watcher<T>` — is
> described in [How SlimFaas Works](how-it-works.md#event-driven-kubernetes-synchronization-watch-as-signal).
> The behavior is configurable under `SlimFaas:KubernetesWatch`:
>
> | Key | Default | Description |
> |---|---|---|
> | `Enabled` | `true` | Set to `false` to restore the legacy fixed-cadence polling |
> | `FunctionsResyncSeconds` | `30` | Safety-net resync for deployments/pods/statefulsets |
> | `JobsResyncSeconds` | `30` | Safety-net resync for jobs |
> | `JobsConfigurationResyncSeconds` | `60` | Safety-net resync for CronJob configurations |
> | `DebounceMilliseconds` | `300` | Event burst coalescing window |
> | `WatchTimeoutSeconds` | `60` | Watch stream rotation (server-side close) |
> | `WatchReadDeadlineMarginSeconds` | `30` | Client-side margin over `WatchTimeoutSeconds` after which a stalled connection is abandoned |
>
> If a watch stream cannot be established (for example the ServiceAccount lacks the
> `watch` verb, or the API server is temporarily unreachable), SlimFaas logs a warning
> once and automatically falls back to the legacy polling cadence for the affected
> resources until the stream is restored, so an outdated RBAC never slows
> synchronization down.
>
> **Services are not watched** (the RBAC does not grant it): a change that only
> touches a Service — such as re-pointing the selector of the Service in front of
> the SlimFaas StatefulSet or of a function — is only picked up by the periodic
> resync, so it can take up to `FunctionsResyncSeconds` (30 s by default) to
> propagate instead of a few hundred milliseconds. Lower that value if Service
> objects change frequently in your cluster.

The first manifest creates the namespace, ServiceAccount and RBAC. The SlimFaas manifest installs the listener policy, public and private Services, runtime configuration, StatefulSet and discovery Service. The functions manifest installs the policy protecting `fibonacci4` before deploying the example functions. Functions carry annotations for visibility, inactivity, concurrency, dependencies and scaling. `fibonacci2` depends on `fibonacci1` and MySQL; MySQL is included to demonstrate orchestration dependencies. The sample API itself does not query it.

The `fibonacci` job is configured by SlimFaas. The additional `fibonacci5` CronJob is suspended in Kubernetes and discovered by SlimFaas through its annotations. Functions can scale to zero before you finish these steps, so their absence from the pod list alone is not a startup failure.

Keep `podManagementPolicy: OrderedReady`: one healthy Raft member starts before the next. Image downloads and volume provisioning can make the initial startup take several minutes. The demo exposes data APIs publicly; review this choice when adapting it to your own environment.

## Isolate public and private function calls

The base demo enables both listeners and installs two standard NetworkPolicies. The public listener accepts function invocations from any namespace. Pods in `slimfaas-demo` can also reach the private listener. Run your ingress controller and untrusted workloads outside that namespace.

| Caller | Destination | Result |
| --- | --- | --- |
| Ingress or workload | `slimfaas-public:5001/function/…` | Public paths succeed. Private paths return HTTP 403. |
| Same-namespace workload | `slimfaas-private:5000/function/…` | Both public and private paths succeed. |
| Other namespace | `slimfaas-private:5000` | The CNI blocks the connection. |
| Ordinary pod in either namespace | Protected function Service or pod IP | The CNI blocks the connection. SlimFaas pods can reach the backend. |
| SlimFaas replica in `slimfaas-demo` | `slimfaas:3262` or another SlimFaas pod IP on TCP 3262 | The internal SlimData API and Raft replication are reachable. |
| Ordinary application pod in either namespace | Same SlimData Service or pod IP on TCP 3262 | The CNI blocks the connection. |

The same rules apply to `/async-function`. The public port serves only these two invocation routes. Use the internal Service for the dashboard, events, callbacks, probes and other APIs, which keep their existing endpoint-specific checks. The dedicated WebSocket port is reachable within the namespace, and port 3262 admits only pods selected by `app: slimfaas` in the same namespace. If you change the Raft port, update the container, discovery Service and NetworkPolicy together. [SlimData peer access](security.md#restrict-the-slimdata-api-to-slimfaas-peers).

`fibonacci4` declares `SlimFaas/DefaultVisibility: "Private"` on its pod template. The backend policy selects those pods by their existing `app: fibonacci4` label. When adding a private function, apply a corresponding pod selector and review all policies selecting it. Kubernetes combines their allowed ingress rules. [Application and network security](security.md).

To check enforcement after deployment, run the access chapter of the guided tour from the repository root. It creates temporary curl pods in two namespaces, exercises both function listeners, and checks direct calls to the private backend. It also checks SlimData through its headless Service and by pod IP, using the real `slimfaas-0` replica as an allowed caller and the two curl pods as denied callers. The test removes its fixtures and requires permission to create a namespace.

```bash
bash demo/kubernetes-access-tour.sh "$(kubectl config current-context)" slimfaas-demo
```

If updating an older demo, remove any external route to port 5000 or to a private backend before rolling out the new configuration. Reapply any optional Ingress or NodePort from this checkout after the three SlimFaas replicas are ready. Keep the existing headless Service and its PVCs.

**Cilium** is the recommended advanced CNI. Use its standard Kubernetes NetworkPolicy support with policy enforcement in the default mode. Enable Hubble to inspect forwarded and dropped flows during the test. The policies also work with other enforcing CNIs. For kind, create the cluster with `networking.disableDefaultCNI: true`, install Cilium with `ipam.mode=kubernetes` and wait for its DaemonSet before deploying the demo. [Cilium installation on kind](https://docs.cilium.io/en/stable/installation/kind/) · [Hubble setup](https://docs.cilium.io/en/stable/observability/hubble/setup/) · [Kubernetes NetworkPolicy semantics](https://kubernetes.io/docs/concepts/services-networking/network-policies/).

## Open the dashboard

Start the port-forward in a terminal and leave it running:

```bash
kubectl -n slimfaas-demo port-forward service/slimfaas-private 30021:5000
```

Open **http://127.0.0.1:30021/**. In a second terminal:

```bash
export BASE_URL=http://127.0.0.1:30021
curl -i "$BASE_URL/ready"
curl -fsS "$BASE_URL/status-functions"
curl -fsS "$BASE_URL/function/fibonacci1/hello/kubernetes"
```

Expect `200 READY`, a function list and a greeting. Keep the network map visible during the next steps. Port-forward selects a pod; restart it if that pod is replaced. It is a convenient local access method, not a production ingress.

## Readiness and Raft discovery

Use `/ready` on port 5000 for the readiness probe and `/health` for the liveness
probe, as in the demo. `/ready` returns 503 while the node lacks a leader,
consensus, protocol compatibility or completed snapshot restoration. `/health`
can still return 200: the process must remain alive to participate in recovery.
The demo also allows 300 seconds for the `/health` startup probe before enabling
liveness checks. Retained-state initialization can wait for the existing
200-second membership announcement deadline when a peer is silent. Set the
startup allowance to cover your restoration budget; liveness must not repeatedly
replace a recovering process before its HTTP listener opens.

The demo uses the following Services:

| Service | Configuration | Use |
|---|---|---|
| `slimfaas` | Headless, `publishNotReadyAddresses: true` | Stable per-pod DNS for Raft, including unready members. |
| `slimfaas-public` | ClusterIP, port 5001 | Public synchronous and asynchronous functions. Target this Service from an Ingress or Gateway. |
| `slimfaas-private` | ClusterIP, port 5000 | Dashboard, tour APIs and calls to public or private functions from the demo namespace. |
| `slimfaas-http` | ClusterIP, ports 5000 and 5003 | Internal HTTP and WebSocket traffic for existing clients and jobs. The same listener policy applies. |

Keep the StatefulSet's `serviceName` and the Raft URL template tied to the
discovery Service. The demo pins `SlimFaas__BaseSlimDataUrl` explicitly so adding
an application Service cannot change member identities. Do not point application
traffic at the discovery Service: publishing unready addresses deliberately
bypasses readiness filtering there. Port-forward is also a direct diagnostic
connection and does not demonstrate normal Service routing.

When adapting an existing deployment, preserve its Raft DNS names and PVCs.
Prepare discovery independently of readiness before switching the readiness
probe. Changing an existing Service's `clusterIP` to `None` requires a planned
Service replacement; it is not an in-place patch. For a full restart of an
existing multi-member cluster, `OrderedReady` can wait for quorum before creating
the other members. Plan quorum restoration explicitly; the demo's initial
one-member bootstrap does not validate that recovery procedure.

Validate in a disposable cluster that Raft DNS resolves for unready pods while
the application Service excludes them, then confirm recovery and application
traffic after quorum returns. See [Raft diagnostics](opentelemetry.md#slimdata-raft-progress).

### Pod replacement and membership

Keep the requested StatefulSet replica count unchanged during a pod replacement.
SlimFaas defers Raft member removal until its snapshot contains exactly the
requested positive number of distinct, started endpoints with an IP, including
the local endpoint. Missing pods and pods waiting for startup or networking do
not count as a scale-down. Readiness is not required for membership additions.
An intentional scale-down still removes stale members after the configured
number of consecutive complete observations; see [membership reconciliation](how-it-works.md#components-and-responsibilities).

### Recovering a leaderless cluster

This is an operator-controlled procedure, not an automatic repair. A membership
guard prevents premature exclusions during future replacements; it does not prove
why an existing cluster stopped making progress. A timeout in a replication stack
alone is not evidence of disk corruption or a command-protocol mismatch.

1. Pause further rollout actions and preserve the PVCs, Raft identities, image
   version and configuration. Capture private logs and per-node metrics before
   restarting anything; obtain recoverable volume snapshots through your storage
   platform. Keep these artifacts private: logs, metrics and configuration can
   contain application data and internal addresses. Do not attach them to a public
   issue. Never delete the WAL, edit membership files, or force a cold bootstrap
   to recover an existing cluster.
2. Check requested replicas, started pods, discovery and per-node `/health` and
   `/ready`. Reachability of `/health` only establishes HTTP liveness. Check
   `slimdata_raft_has_leader`, `slimdata_raft_has_consensus`, membership counts,
   committed/applied indexes and their progression. Compare the persisted member
   identities using read-only diagnostics; equal counts alone do not establish
   that nodes share the same configuration. If no recoverable voting majority can
   be established, stop and investigate rather than guessing a new membership.
3. When a voting majority with matching configuration is identified and one of
   those members has stopped making progress, restart only that stalled member,
   retaining its PVCs and DNS identity. Keep the other voters running. Do not
   restart all pods or scale to zero as a shortcut. The following command is an
   example for a disposable demo after selecting the member, not a prescribed
   ordinal for an existing deployment:

   ```bash
   namespace=slimfaas-demo
   restart_pod=slimfaas-2
   kubectl -n "$namespace" delete pod "$restart_pod" --wait=true
   ```

4. Allow the replacement to start, then observe election and replication for up
   to two minutes. Verify a common leader and consensus on the voting majority,
   successful `/ready` responses, and committed/applied progress. Stop if these
   checks fail; do not enter a restart loop. Once quorum is stable, let an excluded
   member rejoin through normal reconciliation. If it also needs a restart, perform
   that separately and repeat the checks. Confirm all expected members and verify
   application data before resuming normal rollout actions. Passing `/health` or
   an unchanged applied index on an idle cluster is not sufficient validation.

Use direct per-pod diagnostics so a Service cannot hide an unhealthy member. For
example, in separate terminals:

```bash
kubectl -n slimfaas-demo port-forward pod/slimfaas-0 30021:5000
```

```bash
curl --fail http://127.0.0.1:30021/health
curl --fail http://127.0.0.1:30021/ready
curl --fail --silent http://127.0.0.1:30021/metrics |
  grep -E '^slimdata_raft_(has_leader|has_consensus|member_count|last_log_index|committed_log_index|applied_log_index) '
```

Repeat for each pod, restarting port-forward after a pod replacement. Prepare the
discovery Service and application Service separation described above before
changing an existing readiness probe to `/ready`. Preserve existing Raft DNS
names; a Service replacement or a full restart under `OrderedReady` requires its
own maintenance procedure. Validate those changes in a disposable cluster first.

## Discover the features

Follow the [Guided Tour](guided-tour.md) and select **Kubernetes** in Bruno. Use the private port-forward above for the dashboard and all tour chapters. The [private access exercise](guided-tour.md#understand-private-access) compares both listeners and checks isolation from actual pods.

The core tour does not require Kafka. To explore lag-based wake-up later, follow the [Kafka guide](kafka.md) and its demonstration manifests.

## Other access methods

For clusters exposing NodePort to the host:

```bash
kubectl apply -f demo/slimfaas-nodeport.yml
```

Node port `30021` forwards only to the public function listener on port 5001. The manifest also exposes the public `fibonacci1` sample directly on node port `30022`. Use the private port-forward above for the dashboard. With kind or a remote cluster, the node address and host port mappings may differ from localhost. This Service uses `externalTrafficPolicy: Local` to preserve source IP; send requests to a node with a serving SlimFaas pod.

For Ingress, adapt `demo/slimfaas-ingress.yml` to your ingress controller and hostname, then apply it. It targets `slimfaas-public:5001` for function invocations. Configure TLS at the ingress controller. Internal WebSocket clients use `slimfaas-http:5003`. [Clients](clients.md).

## Adapt the installation

Use the demo as an executable starting point. For your own namespace, update every manifest's namespace, ServiceAccount bindings, service addresses and job environment URLs together. Keep the Raft port internal and preserve durable storage when restarting nodes.

SlimFaas verifies the API server certificate with the CA projected into its pod. If your API server presents a certificate that cannot be validated, `SlimFaas__KubernetesSkipTlsVerify=true` restores the unverified connection and logs a warning at startup; prefer fixing the certificate. If you configure a single listener in another installation and a reverse proxy must pass the original client address for private functions, declare its own address in `SlimFaas__TrustedProxies__0` (a fixed IP or a proxy-only subnet, never the pod CIDR: every address in that list may claim any client address); otherwise `X-Forwarded-For` is ignored. See [Functions](functions.md#how-callers-are-classified).

Add `SlimFaas/Function: "true"` and the desired scaling annotations to your workload's pod-template metadata. Ensure its Service, HTTP port and health probes match the application. See [Functions](functions.md), [Autoscaling](autoscaling.md), [Jobs](jobs.md) and [How It Works](how-it-works.md) for complete configuration details.

## Troubleshooting

| Symptom | What to check |
|---|---|
| PVC stays Pending | Default StorageClass, provisioner, available capacity and PVC events. |
| Pod stays Pending or fails | `kubectl -n slimfaas-demo describe pod <pod>` and `kubectl -n slimfaas-demo get events --sort-by=.lastTimestamp`. |
| No cluster readiness | `kubectl -n slimfaas-demo logs slimfaas-0`; inspect storage, service discovery and RBAC. |
| Connection refused locally | Leave the port-forward running and check port `30021` is free. |
| Function does not wake | Inspect its annotations, dependencies and readiness probes; check SlimFaas logs. |
| Data API returns 404 | Check `Data__DefaultVisibility`, the caller's visibility and the actual stored ID. |

## Stop and remove

Stop port-forward with **Ctrl+C**. To remove only the demonstrated workloads:

```bash
kubectl delete -f demo/deployment-cron.yaml
kubectl delete -f demo/deployment-functions.yml
kubectl delete -f demo/deployment-mysql.yml
kubectl delete -f demo/deployment-slimfaas.yml
```

The last manifest also declares the demo namespace: deleting it removes the namespace and its remaining resources, including PVCs. Use this cleanup only for the dedicated `slimfaas-demo` environment. To preserve data while pausing SlimFaas, scale its StatefulSet to zero instead and keep the namespace and volumes.
