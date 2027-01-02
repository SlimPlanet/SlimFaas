# Native local development mode

`slimfaas local` starts functions, Jobs, auxiliary development processes, and
one to three real SlimFaas/Raft nodes directly as operating-system processes.
It is intended for development: processes share the host network and no CPU,
memory, or security isolation is applied.

Docker and Kubernetes are not required. Install the runtimes used by the
commands in your manifest, such as the .NET SDK or Node.js, and ensure the
configured port ranges are available.

The existing `Local` orchestrator remains available for deterministic tests.
The CLI uses the separate internal `Process` orchestrator and a single
loopback-only, token-authenticated supervisor.

On macOS, each runtime node is started through the system `/bin/sh` wait
implementation. This keeps a suspended node from blocking the .NET 10
supervisor's child-process reaper and delaying unrelated Jobs. The shell passes
the command arguments literally, forwards termination, and preserves the runtime
exit status. Node logs distinguish `started pid=` (the owned launcher) from
`runtime pid=` (the node to suspend during fault tests). Other platforms start
nodes directly. The launcher uses only macOS system tools and also works in
Native AOT bundles without a .NET SDK.

For a ready-to-run demonstration without installing .NET or Node.js, use [Get Started in Local](get-started-local.md). That guide also provides the complete [Git clone, branch selection and npm/dotnet build workflow](get-started-local.md#run-from-a-git-clone). The commands below are a shorter path for development from a Git checkout.

## Quick start

The repository contains a complete [`slimfaas.local.yaml`](../slimfaas.local.yaml)
demo.

The base demo includes DLQ capture for `fibonacci1` and two `orders` Stream
subscriptions. `fibonacci3` uses `Public:replica-check:BroadcastAll` and
`Public:agent-responses:BroadcastAny` to demonstrate both modes on two local processes.
Try [broadcast delivery](guided-tour.md#broadcast-to-two-ready-replicas), the [DLQ exercise](async-functions.md#native-local-exercise)
or the complete [Guided Tour](guided-tour.md).

Native local mode enables the DLQ dashboard and Public DLQ management by default,
like its existing Public Data APIs. It is a trusted development environment, not
an access-isolation boundary: retained bodies, replay and deletion are accessible
to local clients. Explicit `SlimFaas__DeadLetterQueue__EnableFront` and
`SlimFaas__DeadLetterQueue__DefaultVisibility` environment values override these
local defaults. Production runtime visibility defaults remain unchanged.

### Run the demo from a Git clone

With the .NET 11 SDK (`11.0.101` or later), Node.js 26 or later, and npm installed, clone the repository and
start the demo directly from its root:

```bash
git clone https://github.com/SlimPlanet/SlimFaas.git
cd SlimFaas

dotnet run --project src/SlimFaas -- \
  local validate -f ../../slimfaas.local.yaml

dotnet run --project src/SlimFaas -- \
  local up -f ../../slimfaas.local.yaml
```

In Windows PowerShell, keep each command on one line because `\` is not a
PowerShell line-continuation character:

```powershell
dotnet run --project src/SlimFaas -- local validate -f ../../slimfaas.local.yaml
dotnet run --project src/SlimFaas -- local up -f ../../slimfaas.local.yaml
```

The first `dotnet run` restores and builds SlimFaas and its web interface. The
`../../slimfaas.local.yaml` path is relative to the `src/SlimFaas` working
directory configured by the repository launch profile.

Keep `local up` running and, from another terminal in the cloned repository,
test the dashboard and a demo function:

```bash
curl http://127.0.0.1:30020/status-functions
curl http://127.0.0.1:30020/function/fibonacci1/hello/local
```

Open <http://127.0.0.1:30020/> to view the live interface. Press `Ctrl+C` in
the first terminal to stop the demo.

### Understanding the Fibonacci scaling demo

Enqueue work on `fibonacci1` and open **Views → Scaling** at
<http://127.0.0.1:30020/#/live/scaling> to observe the decisions:

```bash
curl -i -X POST http://127.0.0.1:30020/async-function/fibonacci1/fibonacci \
  -H 'Content-Type: application/json' -d '{"input":10}'
```

Sustained queued work can scale the function up to its configured maximum of
10 replicas. The tutorial allows up to ten concurrent async requests across the
function, with one request per replica, so additional ready replicas can increase
processing capacity. Three settings explain the subsequent descent:

- The trigger uses `max_over_time(...[30s])`: a queue peak can remain visible
  for 30 seconds after work drains.
- `ScaleDown.StabilizationWindowSeconds: 20` holds recent high recommendations
  for another stabilization window after the recommendation falls.
- `Pods: 1`, `PeriodSeconds: 10` allows at most one replica removal per rolling
  10-second window, producing a gradual `10 → 9 → 8 → … → 0` descent.

These windows control different stages; the first reduction also depends on
metric collection, reconciliation timing, and the observed workload. The HTTP
inactivity timeout of 10 seconds releases the `MinActiveReplicas` activity floor;
it does not bypass the scaling policies. The graph shows requested replica
counts and final targets; process shutdown and readiness can lag those decisions.

Earlier versions could remove two replicas on consecutive decisions because
the first removal was missing from the period-budget calculation. That is a
scaler bug, not an intended effect of the 20-second stabilization window.
See [Policies and stabilization](autoscaling.md#policies-and-stabilization) for
the budget rules, percentage rounding, and in-memory history limits.

### Run with an installed SlimFaas executable

From a directory containing the manifest, run:

```bash
slimfaas local validate
slimfaas local up
```

When the cluster is ready, the console prints:

```text
Entrypoint: http://127.0.0.1:30020
```

Open that URL for the SlimFaas user interface, or use it as the base URL for
function, Job, event, and data requests. `30020` is the stable entrypoint in
the repository demo. Ports starting at `30021` are direct node ports and
should not be used as the application entrypoint in native local mode.

For example:

```bash
curl http://127.0.0.1:30020/status-functions
curl http://127.0.0.1:30020/function/fibonacci1/hello/local
```

## Manifests and overlays

Select another manifest with `-f` or `--file`. Repeat the option to apply
partial overlays from left to right:

```bash
slimfaas local validate \
  -f slimfaas.local.yaml \
  -f slimfaas.local.dev.yaml \
  --env-file .env.local

slimfaas local up \
  -f slimfaas.local.yaml \
  -f slimfaas.local.dev.yaml \
  --env-file .env.local
```

When no `-f` is present, only `slimfaas.local.yaml` is loaded. SlimFaas does
not discover an override or `.env` file automatically.

When using the framework-dependent build from this repository:

```bash
dotnet run --project src/SlimFaas -- local validate \
  -f ../../slimfaas.local.yaml
dotnet run --project src/SlimFaas -- local up \
  -f ../../slimfaas.local.yaml
```

The repository launch profile uses `src/SlimFaas` as its working directory,
which is why repository-root files use the `../../` prefix in these commands.

### Local secrets

YAML mappings are merged recursively, while scalars and sequences such as
`command`, `dependsOn`, and `schedules` are replaced by the last file that
defines them. An empty sequence clears an inherited sequence. Set a value to
`null` to remove an inherited field, annotation, environment variable,
function, Job, or auxiliary process:

```yaml
functions:
  fibonacci:
    environment:
      UNUSED_IN_DEV: null
    command: ["dotnet", "watch", "run", "--project", "samples/Fibonacci"]
```

Only the effective merged document must be complete. Runtime paths,
`workingDirectory`, and `state.directory` are always relative to the first
YAML file.

`--env-file` is repeatable and accepts dotenv entries (`KEY=VALUE`), comments,
quoted values, and an optional `export` prefix. Physical multiline values are
not supported. Later env-files override earlier ones, and the environment of
the `slimfaas` process has the highest priority. Values are only used when the
effective YAML references them:

```yaml
functions:
  fibonacci:
    environment:
      DATABASE_PASSWORD: "${FIBONACCI_DATABASE_PASSWORD}"
```

The merged YAML and env-file contents are not written to the state directory
or logs. Keep `.env.local` and secret overlays out of source control. Prefer
function, Job, or auxiliary-process `environment` entries for secrets: a
secret interpolated into `command` can be visible through operating-system
process inspection.

See [the development overlay](../slimfaas.local.dev.yaml) and
[the env-file example](../.env.local.example).

Use `--clean` to discard persistent local state:

```bash
slimfaas local up --clean
```

For safety, SlimFaas only deletes a directory containing its
`.slimfaas-local.json` ownership marker. Changing `cluster.nodes` for an
existing persistent state, or opening an unsupported marker schema, requires
`--clean`.

## Kubernetes-compatible function metadata

Everything under `functions.<name>.annotations` uses the exact Kubernetes
annotation names and value formats. In particular, JSON strings for
`SlimFaas/Configuration`, `SlimFaas/Schedule`, and `SlimFaas/Scale` can be
copied from `spec.template.metadata.annotations`. `SlimFaas/Function: "true"`
is required.

Structural YAML keys are case-insensitive, so both `environment` and
`Environment` work. Documentation uses camel case.

`SlimFaas/Scale.ReplicaMax` limits scale-out. Without that annotation, the
maximum is the largest active or idle minimum across the function annotations and all schedule entries. An explicit maximum must accommodate every configured minimum.

At local cluster startup, managed functions begin at `MinIdleReplicas`.
The scaling loop applies the current schedule. An HTTP request, event or explicit wake can raise a running function to its active minimum.

## Route a function to an IDE debugger

Set `functions.<name>.debugUrl` in a local, unversioned overlay to route the
function to a process started by an IDE:

```yaml
# slimfaas.local.debug.yaml
functions:
  fibonacci1:
    debugUrl: "http://127.0.0.1:5051"
```

Start the debug target with a fixed binding. For ASP.NET Core, set this in the
IDE launch profile or environment:

```text
ASPNETCORE_URLS=http://127.0.0.1:5051
```

Then apply the overlay after the normal manifest:

```bash
dotnet run --project src/SlimFaas -- local up \
  -f ../../slimfaas.local.yaml \
  -f ../../slimfaas.local.debug.yaml
```

Without the second `-f`, the function returns to its normal `command`. The
overlay is read only at startup; switching a target while the cluster is
running is not supported.

`debugUrl` must be an absolute `http` URL with an explicit port. A base path is
allowed, for example `http://127.0.0.1:5051/my-function`; query strings and
fragments are rejected. The port must not conflict with the entrypoint, node
HTTP, or Raft ports. A loopback or `localhost` debug port is also reserved from
`processPorts` and auxiliary processes.

While debug routing is enabled, SlimFaas does not start, restart, shut down, or
scale the function command. It advertises one virtual
`<function-name>-debug` replica and probes `debugUrl + health.path`. The
function is `Starting` until the IDE process answers successfully, becomes
`Running`, and returns to `Starting` if the process stops. Probes continue
without a fallback to the normal command. Synchronous calls keep their normal
HTTP timeout behavior, while asynchronous calls remain queued until the
endpoint is ready.

The URL can also be supplied from the existing `.env.local` mechanism:

```yaml
functions:
  fibonacci1:
    debugUrl: "${FIBONACCI1_DEBUG_URL}"
```

```dotenv
FIBONACCI1_DEBUG_URL=http://127.0.0.1:5051
```

Pass `--env-file ../../.env.local` together with both manifests. The repository
ignores `slimfaas.local.debug.yaml` and `.env.local` so developer-specific
ports are not committed accidentally.

## Dynamic ports

`processPorts` is one global pool shared by all functions and auxiliary
processes using `port: auto`. At scale-out, SlimFaas selects the first free
port, verifies it immediately before launch, and keeps it for the process or
replica identity across crash restarts. Function allocations are persisted in
persistent mode and released at scale-down.

The following placeholders are expanded independently for every replica in
command arguments, environment values, annotations, health checks, and
shutdown hooks:

- `{port}`: the allocated TCP port;
- `{replica}`: the zero-based replica index.

SlimFaas always sets `PORT`, `SLIMFAAS_PORT`, and
`SLIMFAAS_REPLICA_INDEX`. If `ASPNETCORE_URLS` is absent, it defaults to
`http://127.0.0.1:{port}`. For an explicit ASP.NET Core binding:

```yaml
environment:
  ASPNETCORE_ENVIRONMENT: Development
  ASPNETCORE_URLS: "http://127.0.0.1:{port}"
```

The real port is advertised in `PodInformation.Ports` and substituted into
annotations such as `prometheus.io/port`. If the pool is exhausted, the
desired replica remains visible with `StartFailureReason=PortRangeExhausted`
and is retried after a port becomes free.

## Auxiliary development processes

Use `processes` to launch frontends, file watchers, emulators, and other tools
alongside the SlimFaas cluster:

```yaml
processes:
  fibonacci-front:
    command: ["npm", "run", "dev", "--", "--host", "127.0.0.1", "--port", "{port}"]
    workingDirectory: samples/FibonacciReact
    environment:
      BROWSER: "none"
      VITE_SLIMFAAS_URL: "http://127.0.0.1:30020"
    port: auto
    restartPolicy: always
```

Each entry starts exactly one process and is deliberately absent from
`DeploymentInformation`, autoscaling, function readiness, routing, and the
public SlimFaas control API. Its running state can only participate in the
local dependency checks described below. Commands run without a shell. On
Windows, executable wrappers such as `npm.cmd` and `.bat` files are resolved
through `ComSpec`; the same `["npm", "run", "dev"]` command therefore remains
portable.

`workingDirectory` defaults to `.` and is relative to the first YAML file.
`environment` follows the same overlay, `${VARIABLE}`, and secret-handling
rules as functions. Names must use lowercase letters, digits, `.`, `_`, or
`-`, start with a letter or digit, and contain at most 63 characters.

`port` can be omitted, set to a fixed integer, or set to `auto`. An automatic
port comes from `processPorts`; a fixed port may be inside or outside that
range. Configured process ports are reserved before functions start. When a
port is configured, `{port}` is replaced in command arguments and environment
values and `PORT` is injected. Using `{port}` without configuring `port` is a
validation error.

`restartPolicy` is case-insensitive and supports:

- `always` (default): restart after any exit or launch failure;
- `onFailure`: restart only after a non-zero exit or launch failure;
- `never`: make one attempt, which is useful for one-off setup commands.

Retries use an exponential delay from 1 to 30 seconds, reset after 30 seconds
of stable execution. A process ending never terminates the cluster. During
shutdown, restarts are disabled and every remaining process tree is
terminated. Output is prefixed with `[process/<name>]` and also written to
`logs/process-<name>.log`.

### Local-only process dependencies

A function, Job, or scheduled Job can wait for an auxiliary process by using
`processes:<name>` in its normal `SlimFaas/DependsOn` annotation:

```yaml
functions:
  orders-api:
    annotations:
      SlimFaas/Function: "true"
      SlimFaas/DependsOn: "orders-database,processes:database-emulator"

processes:
  database-emulator:
    command: ["database-emulator", "--port", "{port}"]
    port: auto
    restartPolicy: always
```

In native local mode, `processes:database-emulator` is ready while that managed
operating-system process is running. A function waiting at zero is not scaled
up, and a Job remains queued, until all its process dependencies are running.
There is no health probe for auxiliary processes, and losing a dependency does
not scale down a function that is already running.

The referenced name must exist under `processes`; `slimfaas local validate`
rejects missing or empty process names. Docker and Kubernetes deliberately
ignore every `processes:` entry, so the same annotation can combine a deployed
dependency such as `orders-database` with its local development replacement.

For example, a one-off asset generator can be declared as:

```yaml
processes:
  generate-assets:
    command: ["npm", "run", "generate"]
    workingDirectory: samples/FibonacciReact
    restartPolicy: never
```

## Jobs

Persistent Local mode journals each job plan under `jobs/` in its state directory
before acknowledging creation to the distributed queue. After a supervisor restart,
unfinished jobs resume with their original run name and arguments. An interrupted
attempt can execute again: job side effects must tolerate at-least-once delivery.
Completed, failed and explicitly deleted runs remain recorded until their configured
TTL expires. Process exit failures retain the configured finite backoff policy.
On orderly shutdown the supervisor gives active jobs one final monitor interval
(250 ms in parallel) to exit. It saves observed outcomes and pending journal
transitions before releasing the processes. A forced stop leaves a running
plan eligible for recovery. A failed final journal write surfaces at shutdown.

Keep the state directory and the manifest configuration for unfinished jobs. An
unreadable job record or missing configuration for an unfinished run stops startup
with an error; Local never deletes that evidence to obtain an empty successful start.
During supervision, a journal I/O failure retains the last durable plan and pending
transition. The affected job remains `Pending` until its transition is flushed; the
monitor reports the failure once, reconciles pending state on later cycles, and
reports storage recovery. New creations and deletions still fail explicitly if
their state cannot be persisted. Process failure backoffs remain finite; a journal
write does not keep a client request open through an unbounded retry loop. These
guarantees cover process crashes and restarts with retained
storage; they do not certify device or host power-loss behavior.

Each node loads the supervisor's job configuration before opening its HTTP
listener, including after a crash. The periodic refresh interval therefore does
not create a window in which a declared job is queued under `Default`. Native
local mode only provides a default job command when the manifest explicitly
declares it; otherwise an undefined job or schedule is rejected with HTTP 400
before it enters SlimData.

Local Jobs use the same `SlimFaas/*` annotations as suspended Kubernetes
CronJobs. For example:

```yaml
jobs:
  fibonacci5:
    command: ["dotnet", "run", "--project", "FibonacciBatch.csproj", "--"]
    workingDirectory: samples/FibonacciBatch
    annotations:
      SlimFaas/Job: "true"
      SlimFaas/DefaultVisibility: "Public"
      SlimFaas/NumberParallelJob: "1"
      SlimFaas/DependsOn: "fibonacci1,fibonacci2"
      SlimFaas/Schedules: '[{"Schedule":"*/2 * * * *","Args":["39"]}]'
    ttlSecondsAfterFinished: 60
    backoffLimit: 1
    restartPolicy: Never
```

`SlimFaas/Job: "true"` is required. `DefaultVisibility` defaults to `Private`,
`NumberParallelJob` defaults to `1`, `DependsOn` is comma-separated, and
`Schedules` uses the same JSON array format as the Kubernetes annotation.
The former local fields `parallelism`, `visibility`, `dependsOn`, and
`schedules` have been removed and are rejected rather than treated as aliases.

`SlimFaas/Function`, replica scaling, and event subscription annotations apply
to entries under `functions:`; Kubernetes Jobs are configured with
`SlimFaas/Job` and do not subscribe to function events.

Job commands run without a shell. Arguments from `/job/{name}` are appended to
the configured command; a request cannot replace that executable through
`Image`. CPU and memory fields remain accepted for API compatibility but are
not enforced in process mode.

The normal distributed queue, leader election, dependencies, parallelism, and
schedules decide when a Job is created. The supervisor makes creation
idempotent by `jobFullName`, tracks exit status and `backoffLimit`, and applies
the configured TTL.

Each execution also receives `SLIMFAAS_JOB_NAME` (the Job configuration name)
and `SLIMFAAS_JOB_RUN_NAME` (the generated execution name). Because native
processes share the host IP, the supervisor rewrites `http://` and `ws://`
URLs that target `cluster.entrypointPort` on `127.0.0.1`, `localhost`, or
`::1` in the Job command and environment. Those calls pass through a
per-execution loopback gateway so the network map can attribute synchronous
and asynchronous function calls to the exact Job execution.

Use the stable local entrypoint in Job environment variables rather than a
direct node port. URLs hard-coded inside the application cannot be rewritten
and remain displayed as external callers.

Managed function replicas also receive a per-replica loopback gateway for local
entrypoint URLs declared in their command or environment. SlimFaas signs the pod
identity and resolves it against its inventory, so recursive function calls appear
between the actual function pods and SlimFaas. Only the initial caller and final
response involve External. Use `cluster.entrypointPort` in application URLs to
retain this attribution. Processes launched independently through `debugUrl` do
not receive automatic environment rewriting.

## Entrypoint and load balancing

`cluster.entrypointPort` is the stable TCP entrypoint used by applications and
developers. Each new connection is sent round-robin to a node whose `/ready`
endpoint succeeds. `cluster.nodeHttpPortBase` is the first direct node HTTP
port; subsequent nodes use consecutive ports. Interrupted connections are
never replayed; a later connection selects from the current ready set.

Set `cluster.nodeH2cPortBase` to reserve a cleartext HTTP/2 (h2c) port on each node. The demo uses `30031–30033` for h2c and `30021–30023` for HTTP/1.1. Keep all ranges disjoint. The shared entrypoint on `30020` forwards connections that start with the HTTP/2 preface to the h2c port. Browsers and other HTTP/1.1 clients can keep using the same address.

```bash
curl -i --http2-prior-knowledge http://127.0.0.1:30020/function/fibonacci1/hello/local
```

The four Fibonacci functions serve HTTP/2 by default. The supervisor uses the [function transport](functions.md#http-versions-and-streaming) for health and shutdown requests. Each node uses `Auto` to detect h2c and remembers the protocol per function, including an HTTP/1.1 fallback.

## Logs and shutdown

If an internal supervision task fails, Local prints its original exception before
disposing processes and storage. A second I/O failure during shutdown therefore
cannot hide the initiating cause in the captured console log.

`local up` stays in the foreground, prefixes and aggregates child output, and
writes the same output below `state.directory/logs`. Every emitted line keeps
its `[function/<name>/<replica>]`, `[job/<name>]`, `[process/<name>]`, or
`[node/slimfaas-<index>]` prefix.

SlimFaas node logs default to `Error` in native local mode so function, Job,
and auxiliary-process output remains prominent. Configure the node verbosity
independently when troubleshooting the local cluster:

```yaml
cluster:
  nodeLogLevel: Warning
```

Accepted values are `Trace`, `Debug`, `Information`, `Warning`, `Error`,
`Critical`, and `None`. The setting applies from the first node bootstrap log
and covers SlimFaas, SlimData, Raft, and ASP.NET Core. Function log levels
remain controlled by each function's `environment`, for example:

```yaml
functions:
  fibonacci1:
    environment:
      Logging__LogLevel__Default: Debug
```

Console OpenTelemetry exporters are disabled for the managed SlimFaas nodes;
functions retain their own telemetry configuration.

`Ctrl+C` and, on Unix, `SIGTERM` call configured function shutdown hooks, then
stop functions, Jobs, auxiliary processes, SlimFaas nodes, and their complete
descendant process trees. The supervisor only returns once every managed
process has exited, so its data and log files are released by then. On
Windows, `Ctrl+C` and `Ctrl+Break` also reach the managed processes directly;
if Windows refuses termination because a process is already stopping, the
supervisor waits. The stop is only reported as successful once that process
and every descendant still alive have exited within the stop budget. A
descendant that Windows refused to terminate and that keeps running fails the
stop instead of being left behind. Descendant handles are captured before shutdown
and retained until exit is confirmed, so an exited intermediate parent or a reused
process identifier cannot hide a surviving grandchild. If the process tree cannot
be captured, termination is still attempted and the stop reports that verification
failed. Forced termination such as `kill -9`, `SIGKILL`, or
`taskkill /F` does not let SlimFaas execute this cleanup and can leave child
processes running.

Processes targeted through `debugUrl` are launched by the IDE, are not managed
by SlimFaas, and are never stopped by it.

## Troubleshooting

- If `http://127.0.0.1:30021/` returns `404`, use the printed entrypoint,
  `http://127.0.0.1:30020/`, for the user interface and application traffic.
- If a function remains `Starting`, inspect its prefixed console output and
  `state.directory/logs`. For `debugUrl`, also check that the IDE process is
  listening on the configured address and that its health endpoint succeeds.
- Run `slimfaas local validate` with the same `-f` and `--env-file` options as
  `local up` to check the manifest, interpolation and overlapping port ranges.
  Before opening state, `local up` checks the entrypoint on IPv4 loopback.
  For node HTTP, h2c and Raft ports, it also checks all IPv4 interfaces and,
  when IPv6 is available, both IPv6-only and dual-stack bindings.
- If a cluster port is already in use, wait for the previous supervisor to
  exit. On macOS, use `lsof -nP -iTCP:30021 -sTCP:LISTEN` with the reported
  port to identify the listener. If an earlier run left a node behind, verify
  its PID against the `runtime pid=` entry in `state.directory/logs/slimfaas-*.log`
  before sending it `SIGTERM`. Retry with the same files once the ports are
  free. A port conflict does not require deleting persistent state.
- Use `--clean` when an earlier state marker is incompatible with a changed
  node count or state schema.

The YAML is intentionally static during a run. Detached mode, supervisor high
availability, resource enforcement, and network isolation are outside this
development-mode scope.

## Stream managed instance logs in the dashboard

Select a managed instance in **Live Stream** to see its details and live logs together in the drawer. When log exposure is enabled, the viewer connects automatically; closing the drawer stops it. **Find in logs** filters the retained output and highlights matching text in yellow.

The supervisor captures output from managed functions, jobs and SlimFaas nodes in its log directory. The dashboard reads an authorized instance through the authenticated supervisor channel; it does not receive a filesystem path. IDE `debugUrl` processes and external WebSocket clients have no captured log source.

The base configuration keeps `SlimFaas:ExposeLogs=false`. The tutorial manifest explicitly enables it for its nodes:

```yaml
cluster:
  exposeLogs: true
  nodeLogLevel: Error
```

An explicit environment setting takes precedence over the manifest, including disabling tutorial logs:

```bash
SlimFaas__ExposeLogs=false dotnet run --project src/SlimFaas -- local up -f ../../slimfaas.local.yaml
```

`cluster.exposeLogs` defaults to `false` for other manifests. Log level and log exposure are independent: `nodeLogLevel: Error` can leave only supervisor start/stop messages when there are no application errors. Log streaming follows the selected instance generation, detects file rotation/truncation, and stops when the viewer disconnects. See [instance logs](user-interface.md#instance-logs) for access semantics, filters and retention limits.


## Reliability testing

Process output continues on the console if its optional log file cannot be
written (for example, a full log volume). The supervisor reports the first file
logging error and reports recovery with the number of failed writes. File output
during the failure may be incomplete. A file-log write or final-flush error does
not terminate the supervisor. This does not suppress errors from Raft, WAL,
snapshot or artifact storage.

When DotNext reports a terminal WAL state (for example, a snapshot write failed
while the disk was full), the runtime logs a critical error and lets the host
stop. The local supervisor then restarts the node with the retained WAL,
snapshots and files. After an exit, the supervisor defers restart while the
existing WAL volume reports zero available bytes. It checks again on each
monitor cycle after backoff. A volume that cannot report free space retains
the normal retry policy. The diagnostics worker keeps reporting ordinary transient failures;
loss of quorum alone does not trigger this restart. Persistent corruption still
requires investigation and is never repaired by deleting storage automatically.

For persistent three-node recovery tests, see the
[SlimData reliability campaign](slimdata-reliability.md). It drives real Local
functions and APIs during owned process outages and preserves all volumes/logs.

## External metrics demo

`slimfaas.local.external-metrics.yaml` runs a Python standard-library exporter as an
auxiliary process and scales independent workers from zero. It uses the same
`SlimFaas/Scale` JSON as Kubernetes, with a loopback exporter URL. Run it separately
from the main demo because their cluster ports overlap:

```bash
dotnet run --project src/SlimFaas -- local validate -f ../../slimfaas.local.external-metrics.yaml
dotnet run --project src/SlimFaas -- local up -f ../../slimfaas.local.external-metrics.yaml
curl -X PUT 'http://127.0.0.1:9090/pending?value=73'
curl http://127.0.0.1:30020/status-functions
```

See [external autoscaling](autoscaling.md#external-metrics-and-opt-in-wake-up) for the
opt-in flag, dependency behavior, rollout and rollback. This optional source-checkout
demo requires Python 3.10+; the standard precompiled tutorial bundle is unchanged.

## Automated migration smoke test

After publishing the native runtime for the host RID, run the source demo smoke
test from the repository root (macOS ARM64 shown):

```bash
dotnet publish src/SlimFaas/SlimFaas.csproj -c Release -r osx-arm64 -o artifacts/native-local/runtime
python3 .bin/test-native-local.py --runtime artifacts/native-local/runtime/SlimFaas
```

It validates the manifest, starts three nodes on ports 30020–30023 and 30031–30033,
checks HTTP/2 responses from Fibonacci, waits for a job, then restarts the cluster and verifies
persisted data. Its temporary state is isolated from the normal demo directory;
logs are kept in `artifacts/native-local`. The same check runs on pull requests.
