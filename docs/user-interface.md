# SlimFaas User Interface

Open the SlimFaas root address (for example, `http://127.0.0.1:30020/`) to watch live traffic across the cluster. The map fills the browser window. Select an actor to inspect it, or open **Actors** and search by name or replica identifier. **Views** provides the global inventories, including when the cluster has no workloads. The adjacent GitHub link opens the SlimFaas repository.

![Live Stream home showing a sleeping function and its Wake up button](images/dashboard/traffic-home.png)

Replica circles and job execution squares show their lifecycle. Amber means starting, green means ready or running, purple means terminating or finishing, red indicates a crash or failure, and slate blue marks a successful completion. Gray means the state is unknown. Open **Filters** for the legend, or select an instance in **Actors** to read its state. A scheduled job shows its earliest next run in the browser’s local date, time and time zone, including seconds.

Zoom into a Deployment or StatefulSet to see its total CPU and memory requests, then zoom further to read each replica’s requests. The **Live Stream** bar sums the effective Kubernetes requests of present, nonterminal workload pods, job pods and SlimFaas nodes. During a rollout, both the terminating pod and its replacement count until the old pod reaches a terminal phase or disappears. Filters leave the cluster total intact. A pod with an observed spec and no requests contributes zero. **Unavailable** means the runtime has no pod resource observation, and **partial** identifies a total with missing observations.

The SSE state frame exposes the aggregate as `Requests` with `CpuMillis`, `MemoryBytes`, `KnownPods` and `UnknownPods`. The optional `Lifecycle` and `Requests` fields on pods, SlimFaas nodes and job runs describe each observation. A job run aggregates the active pods owned by that execution.

![Requests on each replica and the Deployment total at detail zoom](images/dashboard/replica-requests.png)


---

## Follow a request in the dashboard

Start with [Get Started](get-started.md), then keep this UI open while following the [Guided Tour](guided-tour.md). Each exercise names the request to send from cURL or Bruno and the resulting state or traffic to observe. The UI provides visibility, wake actions and a metadata-only data inventory. Use cURL or Bruno to invoke APIs or inspect stored contents.

## SlimFaasMcp chat connections

The separate SlimFaasMcp application includes a chat page. Configure each server name
with its Streamable HTTP endpoint, for example:

```json
{
  "calculator": "http://localhost:5000/mcp"
}
```

The chat uses LangChain MCP adapters 2 with the legacy MCP protocol mode, preserving
Streamable HTTP connections without automatic fallback to the older SSE transport.
Tools remain prefixed by their server name (`calculator_add`) and return standard
LangChain content blocks. Failed tool discovery stops initialization and displays
the connection error; verify that the configured URL is the server's MCP endpoint.

## 1. What the Page Shows

Select an actor to open a side panel. On mobile the panel fills the screen. Closing it or using browser Back restores the map with its camera, filters and pause state. [Mobile function panel](images/dashboard/traffic-home-mobile-info.png)

- **Overview** presents function, replica, job and node counters, compact searchable tables, and wake-up actions.
- **Live Stream** opens the zoomable traffic map. **Actors**, **Event journal** and **Filters** open on demand. Select a queue to inspect its depth, destination and available dead letters. Select a durable Stream to browse its retained history and subscribers.
- **Set** and **Files** on the map open their corresponding inventories. **Views → Data** lists set keys and file metadata, with expiry and file sizes.
- **Scale** in a managed function’s panel explains each function’s scaling decisions and offers a read-only playground.
- **Dead Letter Queues** provides catalog, filters, failure details, explicit 64 KiB inert body previews/downloads, and confirmed replay/deletion. Traffic combines each function's asynchronous queue and DLQ in one box with separate counters. Both surfaces require `SlimFaas:EnableFront=true`, `SlimFaas:DeadLetterQueue:EnableFront=true` (default false), and dedicated DLQ authorization. See [DLQ configuration and visibility](async-functions.md#visibility-and-dashboard-defaults).
- **Streams** provides retained history, subscriber progress and bounded body previews. It requires global front enablement, `SlimFaas:Streams:EnableFront=true` (default false) and dedicated management access. `SlimFaas:Streams:DefaultVisibility` defaults to Private independently of each Stream's visibility. Disabled or restricted callers see no Stream navigation/live actors/events; direct routes explain the reason. See [Stream configuration](streams.md#visibility-and-dashboard-defaults).

The map shares one caller-filtered status connection across the panels. Instance logs, data inventories and scaling diagnostics open their own subscriptions while in use. See the [Streams gallery](streams.md#dashboard-gallery) for retained history, subscriber progress and message previews.

The views have stable links: `/#/overview`, `/#/live/traffic`, `/#/live/data` and `/#/live/scaling`. A panel link such as `/#/live/traffic?actor=function%3Afibonacci1` opens the actor on the map. Select a function or job name in Overview to open its configuration and paginated instance details. Tables show 100 items per page; completed jobs stay available until their configured retention expires. Executions are attached by the complete configuration name, so configurations such as `fibonacci` and `fibonacci5` never share the same execution row.

Deployment boxes, replica counts and traffic destinations follow the exact workload identity. For names with a common prefix, compact labels keep the end of the name visible. The panel and searchable lists show the complete name.

![Three deployments sharing a name prefix, each with its own replica group](images/dashboard/traffic-speech-deployments.png)

---

## 2. Infrastructure Overview

Overview lists functions detected from deployments, statefulsets, daemonsets and WebSocket clients. Rows show visibility, ready/requested replicas and scale settings. Select a name to inspect configuration, resources, schedules, dependencies, retry settings and individual replicas in a side panel.

Replica and execution lists support search and pagination instead of expanding every instance into the main page. The side panel supports Escape to close and returns keyboard focus to its trigger.

### Why the replica count changed

Zoom in on a Deployment or StatefulSet in **Live Stream**. Under the function
name, the first line shows the leader's decision. The next line gives its
reason. The separate **ready** badge counts ready pods against the number
requested from the orchestrator.

| What the card shows | How to read it |
| --- | --- |
| **↑ Scale up · 1 → 3** · 18 requests · 8 per pod | The controller accepted a target of three pods. Eight running calls and ten waiting calls need more capacity. With **1 / 3 ready**, two pods still need to start. |
| **Hold · 3 pods** · 5 s stabilization window | The controller keeps the higher recent recommendation. Five seconds is the configured window. The time until a reduction depends on subsequent samples. |
| **↓ Scale down · 3 → 2** · 0 requests · 5 s stabilization window | The controller accepted two pods after applying stabilization. The ready badge can stay green through a reduction. |
| **Stable · 1 pod** · Minimum reached | The function has reached its configured minimum. |

These numbers illustrate one configuration. The HTTP line uses demand and the
per-pod threshold at decision time. Live capacity and the queue on the serving
gateway can change before the next decision. The orange capacity warning alone
does not trigger scaling.

**Scale pending** and **Scale failed** distinguish an attempted change from an
accepted target. A recent accepted change stays visible briefly while the new
target settles. A newer decision takes precedence. If the leader has no fresh
summary, the map omits these lines. Select the function and open **Scale →
Diagnostics** for the full signal values, policy limits and decision history.

### Following a replica through scaling

Use **Actors** to select a function, close the details and choose **Show replicas**.
While you stay on the map, each surviving pod keeps its place. If the middle
pod disappears, the gap stays open until a new pod takes it. A large burst can
add blocks to the right of the map. **Cycle replicas** visits occupied blocks
of the selected function. **Fit map** shows the whole map again.

At replica zoom, the circle color shows lifecycle and its symbol shows
admission. Read the bar and the count together. With a limit of 100, a healthy
pod can still accept calls at **79/100** (green) and **80/100** (amber).
At **100/100** (red), all slots are occupied. The ratio has its own line
so a change in the number of digits leaves the pod name in place. In a dense
grid, the count is above the circle. Zoom in further to see the status text.

### Why a ready pod can stop receiving requests

For [per-pod synchronous admission](functions.md#per-pod-admission), select the
function on the map or in **Overview**. The replica table compares HTTP capacity
with recent traffic. Select a pod name to open its rules and scrape details.
The lifecycle circle still shows Kubernetes readiness. At pod zoom the bar shows
in-flight requests divided by the effective limit. Its label explains whether
the gateway can dispatch another request.

| HTTP state | What to check |
| --- | --- |
| Available or Near capacity | Both can receive work. Amber starts at 80% utilization and only affects the display. |
| Full or Function full | A pod or the function has exhausted its slots. Check the reported capacity and configured cap. |
| Paused | A rule stopped admission even if the bar shows spare capacity. Check the first blocking rule by position, its current value and its stop and resume thresholds. |
| Stale sample or No sample | The gateway needs fresh, valid metrics. An unknown limit is shown as `?`. |
| Not ready, Draining or Budget pending | Check readiness, rollout progress or the shared reservation state. |

**In flight** uses local counts in `Local` and committed occupancy in `Strict`.
**Usable** accounts for blockers and remaining function capacity. Several pods
can compete for the same final slot. Read the function total instead of adding
their individual values. Waiting requests are local to the gateway serving the
dashboard.

**Sent · share** counts synchronous dispatch attempts from this gateway to the
current replicas over 30 one-second buckets, including the current second.
Shares use all listed replicas, even when searching or paging. A dash means no
dispatches in the window. Counts are independent of activity sampling and reset
on gateway restart or pod replacement. Connecting to another gateway changes
the observation point.

**Adaptive scraping** shows the last sample's age at snapshot time, interval and
reason. Idle means no demand. Active follows ongoing work. Pressure can mean
a waiting request anywhere in the function, a previous sample under pressure
or local work reaching reported capacity. A waiting request speeds up collection
on every ready pod.

Select the **SlimFaas node** marked **Serving this dashboard** to inspect
[adaptive batching](slimdata-batch-modes.md#metrics). Local mutation rate, fast
path, delay, coalescing window and aggregate queue depth describe SlimData writes.
Peer nodes do not report those values through the current gateway.

The optional `Admission` fields on functions and pods and `Batching` on the local
node reuse the existing status snapshots. Reading them adds no worker scrape
or peer request. Service routing, WebSockets and older snapshots can omit these
fields. A missing observation never implies an idle worker.

---

## 3. Wake-Up Actions

The UI exposes two wake-up actions:

- **Wake up** appears on a sleeping Deployment or StatefulSet with zero requested and ready replicas. Zoom in to use the button directly on the box, or use it in the function’s **Info** panel. It calls `POST /wake-function/{functionName}`.
- **Wake all functions** in the top bar calls `POST /wake-functions`.

SlimFaas coalesces repeated wake-up calls while a wake-up is already in progress for the same function. The UI also applies a short local cooldown to avoid accidental repeated clicks.

---

### Stream deliveries

Open **Streams** and select a Stream to see each subscription's delivery mode.
Select a message to compare its function outcome with the state, attempt,
last status and next retry of each replica. `BroadcastAny` can show an
acknowledged message alongside running requests or pending callbacks.
`Removed` indicates a disappeared replica. `Skipped` indicates a target that
no longer needed dispatch after another replica succeeded.

## 4. Live Status Stream

The UI connects to:

```http
GET /status-functions-stream
```

This endpoint uses Server-Sent Events (SSE). It sends:

- **`state` events**: periodic full snapshots containing functions, queue lengths, jobs, SlimFaas replicas, SlimFaas nodes, front status, `LiveActivitySamplingRatio` and `MaxLiveEventsPerSecond`.
- **`activity` events**: single live network activity events.
- **`activity_batch` events**: grouped live network activity events during bursts.

Replica and caller IP addresses are never sent in the stream's network address fields. Before serializing `state` (including `RecentActivity`), `activity` and `activity_batch`, the server replaces literal IPv4/IPv6 addresses with opaque `id_…` tokens using HMAC-SHA-256 and a private random process key. Equivalent IPv4/mapped-IPv6 forms share a token. An unkeyed hash or public salt is not used because private address ranges can be enumerated.

`Functions[].Pods[].Identity` contains the opaque **identifier** shown by the dashboard. The former `Ip` field is no longer emitted. `SourcePod` and `TargetPod` carry the matching token or an existing pod/job execution name. The dashboard searches names and identifiers and retains replica selection by name. Loopback caller identities are omitted to avoid attributing local tools to a function sharing the same address.

Tokens are consistent across subscribers and peer events served by one process; they change after a restart or when reconnecting to another node. Treat them as transient correlation identifiers, not persistent replica IDs. Raw addresses remain internal to routing and the access-controlled peer activity endpoint. No storage migration or client-side hashing is needed. Stream consumers must migrate from `Pods[].Ip` to `Pods[].Identity` and treat the value as opaque.

The browser reconnects automatically if the stream disconnects. Overview and Data use `?activity=false` on this endpoint to receive status snapshots without an activity subscription. The default remains a full Traffic stream. Both modes share the SSE client quota; metadata streams and status-only views do not activate peer activity scraping.

Activity IDs are opaque and unique across process restarts. Peer activity uses an application HTTP port, excluding the Raft port even when it is listed first (as in native local mode). Peers are read with up to four requests concurrently while Traffic has subscribers, using a 500 ms interval by default. A relative bootstrap window avoids replaying older history and accommodates different host clocks. Subsequent reads overlap by one millisecond and deduplicate by event ID. The internal endpoint retains its array response and additionally supports `windowMs` (bounded to 60 seconds), `X-Activity-Watermark` and `X-Activity-Instance` response headers. Older peers without these headers are primed without replaying their history.

---

## 5. Network Map

![Fifteen jobs on the left and fifteen functions on the right, with three, five and seven workloads per column moving out from SlimFaas](images/dashboard/traffic-pyramids.png)

When `SlimFaas:EnableFront` is enabled, Traffic draws a canvas map of external callers, managed jobs, SlimFaas nodes, queues and functions. The overview groups replicas and executions by workload. Zooming reveals individual instances with no fixed instance-count cap. Groups reserve space for their instances; offscreen points are omitted from drawing.

Jobs appear on the left and functions on the right. Each side grows independently. Up to three workloads share one column. From four workloads, the columns form a pyramid with its narrow end facing SlimFaas. With 15 workloads, the nearest column holds three, the next holds five and the outermost holds seven.

Each compact queue sits between SlimFaas and its workload, vertically centered on the workload. External callers sit above SlimFaas.
Known empty job queues remain visible; observed function queues and retained DLQs keep their existing visibility.
**Set** and **Files** sit below SlimFaas, with compact Streams arranged further below.
Queues, Streams and logical stores are smaller than workload boxes, whose replicas keep their reserved space.

![Compact queues beside workloads and Data stores beneath SlimFaas](images/dashboard/traffic-data-topology.png)

Messages travel in a straight line when the path is clear. Detours use sweeping curves in open space and tighter turns near boxes. The marker follows the same line at a steady speed. A turn adds no extra event or delay. [Watch requests and queued messages passing through SlimFaas](images/dashboard/traffic-rounded-routes.gif).

For a queued message, follow the amber square from SlimFaas to the queue. A second square travels from that queue to the job execution or function replica when the message is dequeued. [Watch deliveries on both sides of the map](images/dashboard/traffic-queue-deliveries.gif).

For larger examples, open the full-size maps of [mixed traffic with 50 jobs and 50 functions](images/dashboard/traffic-pyramids-50.png) and [queue deliveries with 100 jobs and 100 functions](images/dashboard/traffic-pyramids-100.png).

As you zoom out, box names shrink and secondary details disappear. Long names keep their beginning and end with an ellipsis in the middle. Hover over a box or select it to read the full name. On a small screen, use **Actors** to find a name that is too small to read.

Scroll or use the zoom buttons, drag to pan and use **Fit map** to return to the overview. Keyboard users can focus the canvas and use arrow keys, `+`, `-` and Home. The searchable actor table provides another way to select every instance. Selection highlights its connections while retaining other traffic. Use **Show replicas** or **Locate actor** to explicitly center the camera. Enable **Isolate selection** to filter the map and journal to that actor. Active traffic filters are displayed above the map; **Clear filters** restores the global view.

The journal retains at most 5,000 received events. **Pause** freezes the current view; **Resume live** returns to current traffic without replaying the paused interval. Markers are grouped by route and event type and independently limited to 200; the actor inventory is not sampled. Each grouped marker shows its event count. The canvas reports any events omitted by the visual limit separately from the retained journal. Reduced-motion preferences replace movement with static activity highlights.

**Animation speed** offers **Fast (450 ms)**, **Normal (800 ms)** and **Slow (1,400 ms)** for each hop between two actors and remembers the choice in this browser. Fast is the default. This duration is a visual convention, not measured function latency. New arrivals use the browser's monotonic receipt clock, so an older server timestamp does not hide a live event. Returning from Pause, reconnecting or restoring a background tab does not replay stale animations.

Requests use blue circles, publications purple diamonds, queue messages amber squares, replies grey outlined circles and Data access turquoise rounded markers. Queue groups show a FIFO symbol, directional arrows and their exact current length; an observed queue remains visible when empty. External callers use a person and incoming-arrow symbol, covering people and external systems.

An asynchronous function queue and its authorized DLQ share **one box**, with
independent **Async** (queued) and **DLQ** (retained) counters, including zero.
An unavailable queue length stays unknown; it is not inferred from the DLQ count.
The box survives function removal while retained failures remain. Its details
link to DLQ management, and selecting it includes capture/replay events in the
journal. These transitions update counters inside the box rather than inventing
a network hop between two queues. Job queues remain separate, even when a job
and function have the same name. DLQ counters require DLQ dashboard access.

![One asynchronous queue box with separate Async and DLQ counters](images/dashboard/traffic-async-dlq.png)

### Data API traffic and store counters

Authorized `/data/sets` and `/data/files` calls produce a turquoise journey from the exact
function replica or job execution to the handling SlimFaas node, followed by a logical hop
to Set or Files. The second hop waits for the first animation to finish. There is no animated
Data reply. Reads, lists, writes, deletes and numeric Set operations are included; this
pedagogical store hop does not represent Raft replication or measured storage latency.
A function caller first seen in Data activity retains an observed replica while its
inventory snapshot is pending; its ready/requested capacity remains unknown. Generated
job executions remain attached to their job configuration. Unknown callers use External.
Existing signed local gateways identify native processes.

The journal retains correlated `data_request` and `data_access` records, with additive
`DataKind`, `DataOperation` and `DataStatusCode` fields. Failed handler calls retain their
status without an animated successful store access. Capacity/unavailability exceptions
use the same HTTP status as the public response (413, 429 or 503); accepted route casing
and trailing slashes retain canonical operation names. Selection, isolation and event filters
include these records. Sampling or a missing parent can omit a journey; playback never
invents a missing leg.

Each store shows its unexpired item count and logical value volume. Set sizes are the
stored value lengths; Files uses file metadata lengths. TTL records, internal offloaded
request bodies and replica copies are excluded. An unknown file size is counted separately
and the displayed volume is a lower bound. Empty stores show zero, while unavailable
metadata stays unknown. Counters come from the shared inventory cache, refreshed at the
configured state interval; they are not inferred from sampled traffic.

The Traffic SSE `state` frame includes optional `DataSummary` metadata (`Sets`, `Files`,
`SetBytes`, `FileBytes`, `UnknownFileSizes`, `ExpiringSoon`). Summaries and Data activities
follow the same policy as `/status-data-stream`: public data, an internal caller, or
`SlimFaas__ExposeDataMetadata=true` while the front is enabled. The last option grants
metadata visibility only. Restricted clients receive neither Data activity nor a summary,
including through initial history and activity batches. If metadata access is revoked,
the browser cancels active and queued Data hops and discards buffered Data receipts;
restoring access does not replay them. Values, file contents, filenames
and data IDs are never added to activity records. Status-only (`?activity=false`) views do
not request the inventory summary or start another subscription.

### Ordered request and publication paths

![A synchronous request waiting on SlimFaas while its function starts](images/dashboard/traffic-cold-start.png)

At low request volume, each synchronous call follows these steps:

1. The caller sends a message to the SlimFaas replica handling the request.
2. If the function is sleeping, the marker waits on SlimFaas with **Waiting for a ready replica**. Readiness notifications do not create additional trips.
3. At detail zoom, the message moves to the selected function replica. This includes replicas selected by `Local` or `Strict` HTTP admission, such as `fibonacci2` in the native demo. If the inventory snapshot is late, the map waits for the replica identifier.
4. The reply travels from that same replica back to SlimFaas, then back to the original caller, using grey outlined circles.

Steps stay ordered even when the server finishes faster than the animation or delivers several events in one SSE batch. A managed job or known function caller retains its identity on the first and last hops. Waiting reflects observed server activity; the movement duration remains a visual convention.

![A publication delivered to two ready replicas](images/dashboard/traffic-publication.png)

A publication has one incoming trip, followed by one purple diamond from SlimFaas to each ready subscribed replica. The canvas merges publication and HTTP transport records for the same delivery and omits the publication's technical replies. All received records remain available in the journal.

`CorrelationId` links an activity to its preceding activity: dispatches to their ingress, publication deliveries to their publication, and completions to their corresponding start. The JSON shape is unchanged. Queue delivery correlations retain their existing meaning. Older uncorrelated events show their individual physical hop; incomplete correlated events never invent missing hops. Missing parents are discarded after five seconds; unfinished playback is bounded to 5,000 records and expires after five minutes. Pause, reconnect and background-tab restoration discard pending animations.

See [dashboard validation](dashboard-validation.md#ordered-traffic-end-to-end-tests-issue-352) for automated native-runtime browser tests and reproduction commands.

Functions absent from this node’s snapshot but present in received events appear as **Observed traffic · inventory unknown**. Their observed replica identifiers remain selectable; the UI does not infer a ready/requested count from events.

Function groups include a power icon and a textual state: **Sleeping** (zero ready and requested), **Starting** (requested but none ready), **Scaling** (some ready, below requested capacity), **Ready** (requested capacity available), or **Error** when a failed/error pod state is explicitly reported and none are ready. Sleeping is an expected scale-to-zero state, not an error.

Rates describe observed events, not guaranteed request throughput. The actual configured sampling percentage and per-node rate limit are displayed in the UI; network interruptions and bounded server channels can also lose activity. The map aggregates repeated links. Whenever instances are visible at detailed zoom, trajectories retain their actual replica destination even without a selection. **Show replicas** frames a selected function; a brief arrival ring identifies the recipient. Traffic never pans the camera automatically.

When a SlimFaas-managed job calls a function or publishes an event, the incoming activity is matched against
the IP addresses of running jobs. The message then starts from the exact job instance:

- synchronous HTTP and WebSocket calls are displayed as `Job -> SlimFaas -> Function`
- publications fan out from SlimFaas to each ready subscribed replica, retaining the job caller
- asynchronous calls are displayed as `Job -> SlimFaas -> Queue -> Function`

Each job configuration also has its own queue on the map, named `job:<name>` so that it
stays apart from the queue of a function with the same name. `POST /job/<name>` is displayed
as `Caller -> SlimFaas -> job:<name>`, and a scheduled execution enters the queue from
SlimFaas. When SlimFaas creates the execution, the message leaves the queue for that
execution, or for the job group until the status snapshot lists it, never for a function
with the same name. A known job queue shows its current length and stays visible even before its
first message and after it drains. Function queues keep their existing activity-based visibility.
A rejected request (private configuration or image
not allowed) is answered to its caller without entering the queue.

![Independent WebSocket job, left-side job queues and Stream traffic](images/dashboard/traffic-websocket-job.png)

WebSocket inventory is cluster-wide even when each worker connects to only one
node. The Native AOT capture below opens Traffic on `slimfaas-0` while the worker
connects only to `slimfaas-1`. The journal preserves the ingress node for enqueue
and the owning node for delivery, event fan-out and Stream ACKs.

![Cross-node WebSocket traffic with ingress and owner identities in the journal](images/dashboard/traffic-websocket-cross-node.png)

On small screens, navigation wraps so that enabling both DLQ and Streams does not
push either link off-screen; all sections remain reachable by keyboard.

If the running instance disappears from the current status snapshot while the event is
being displayed, the map falls back to the job configuration group. Calls that
cannot be matched to a running job remain attached to the external caller node.

In native local mode, all processes share the host IP. SlimFaas therefore routes local
entrypoint URLs declared in managed function and Job commands or environments through
a per-replica or per-execution loopback gateway. Its signed identity identifies the
known function pod or Job execution without relying on a distinct process IP. Loopback addresses are not treated as
function replica identities, so requests sent from local tools such as `curl` or Bruno
remain attached to the external caller node.

For recursive function calls, the caller is the exact pod found in SlimFaas's inventory.
An internal exchange follows **caller pod → SlimFaas → destination pod**, with replies
returning along the reverse path. The caller and destination can be the same pod.
A single external POST to `fibonacci3/fibonacci-recursive` therefore produces exactly
one incoming message from External and one final response to External; recursive
calls and their replies stay between SlimFaas and the function pods.

![Recursive calls between known function pods](images/dashboard/traffic-recursive.png)

The map is live-only for animations. Historical activity is not replayed into the animation stream when a new browser session starts.

SlimFaas nodes also synchronize recent local activity through the internal endpoint:

```http
GET /internal/activity-events?since=<unix-ms>
```

This endpoint is intended for peer SlimFaas nodes inside the namespace.
While Live Stream is open, a follower can add `scaling=true` to an existing
poll of the leader. A SlimFaas peer receives an object containing `Events`
and compact `Scaling` summaries keyed by function. Older leaders return the
usual event array. The map uses the shared status stream for all functions.
Only opening the scaling panel starts the dedicated diagnostics stream.

### Queue deliveries and the leader

Stream deliveries to WebSocket functions animate **Stream -> selected connection**,
followed by **connection -> Stream** for the matching ACK. A fresh registration
can deliver before its Stream appears in the next SSE inventory snapshot.
The live receipt waits up to five seconds for that metadata instead of being
silently consumed; expired animation waits appear in the omitted count.
This changes playback only, not delivery, retention, or ACK behavior.

A queued delivery produces correlated `dequeue` and `request_out` records. Both remain in the journal, but the canvas represents the attempt once, starting at **Queue → destination replica**. A retry has a new attempt identity and remains visible. This applies to HTTP and WebSocket deliveries without changing the WebSocket client protocol. A queue observed through peer activity also remains visible when its inventory is absent locally; its label is **Queue length unknown** until a snapshot supplies the count.

A queued HTTP attempt ends with one **destination replica → Queue** reply. The
transport response remains in the journal, while the worker's correlated logical
completion drives the animation. An HTTP `202` from the function does not finish
that attempt: for callback-based processing, the queue reply waits for completion.
Replies use the distinct outlined response marker, including when HTTP responses
arrive before the dispatch animation finishes.

![Asynchronous reply returning to the function queue](images/dashboard/traffic-async-queue.png)

`SlimFaasNodes[].Role` is an optional `Leader`, `Follower` or `Unknown` field, separate from readiness. The map marks the current Raft leader in green with a crown and **Leader** label. The collapsed group names it too. During an election or when the known leader cannot be mapped to a managed node, the role is **Unknown**. Endpoint matching stays server-side and includes ports, including the three native demo nodes sharing loopback.

### Instance logs

Select a function replica, job execution or SlimFaas node on the map or in the actor list. Its drawer shows compact **Details** above **Logs**, which automatically loads retained output and follows new lines when log access is enabled. Use **Find in logs**, **Exclude text** and **Case sensitive** to filter the retained buffer. A non-empty **Find in logs** search highlights each occurrence of the searched text in yellow, including newly received matches. The surrounding text, line numbers and timestamps keep their usual background. Only matching lines are shown; clearing the search removes the highlight. Search text is literal, including punctuation and Unicode. Select a container when a Kubernetes pod has more than one. Scroll upward or use **Pause scrolling** to inspect output; **Follow latest** returns to the latest lines. Reception continues while scrolling is paused.

Selection opens the same right-hand drawer as Overview, with details and live output together for individual instances. The drawer is at most 760 px wide and fills the screen on mobile. The map continues to receive traffic behind the modal drawer; close it to interact with the map. Escape, the close button or a click on the backdrop closes the drawer and returns keyboard focus to its trigger. Closing keeps the selected actor and **Isolate selection** filter; use **Open details** to reopen it or **Clear selection** to return to global traffic.

Log source discovery starts when an instance drawer opens; only an authorized, available source starts a log stream. Disabled, denied or unavailable sources show a compact status instead of an empty viewer. Groups, queues and external actors show details only. Closing the drawer, changing the selected instance or losing that instance stops the subscription and pending reconnect attempts immediately. Reopening the drawer loads the current tail and follows new output. The log viewport uses the available drawer height and renders only visible rows plus a small overscan, including when the window is resized.

The viewer retains at most **10,000 lines and 8 MiB of UTF-8 text**, with **16 KiB per line**. Long lines and discarded history are indicated. Only the visible rows are rendered. Log output is displayed as text and terminal control sequences are removed. Filters do not search older output on disk or in the orchestrator.

Reading logs requires both `SlimFaas:EnableFront` and the dedicated **`SlimFaas:ExposeLogs`** option. `ExposeLogs` defaults to `false`. Setting it to `true` grants dashboard visitors access to application output, which may contain addresses or sensitive text written by the application; it does not automatically redact that content. Traffic identities remain protected independently. Tutorial deployments enable logs explicitly.

```json
{
  "SlimFaas": {
    "EnableFront": true,
    "ExposeLogs": true
  }
}
```

Logs are available for native managed processes, Kubernetes containers and Docker containers. External WebSocket clients and IDE processes attached with `debugUrl` show **Logs unavailable**: SlimFaas does not capture their stdout/stderr. Completed job logs remain available while the execution is retained by its orchestrator. Sources are tied to an instance generation; after a restart, use **Reconnect** to discover the current source. Closing the drawer or selecting another instance stops the previous subscription.

The public discovery request requires an instance name:

```http
GET /status-log-sources?kind=function&name=fibonacci1&replica=fibonacci1-0
GET /status-logs-stream?source=<Id returned by discovery>&tail=10000
```

`kind` is `function`, `job` or `slimfaas`; `name` is the function/configuration name, or `slimfaas` for nodes. For jobs, `replica` is the full execution name. Discovery returns `Status` and `Sources` containing `Id`, `Name` and `Container`. Source references are portable across SlimFaas nodes and are revalidated against managed resources; they are not authorization tokens. Browser requests cannot supply a filesystem path or upstream URL.

The SSE stream emits `log_state` (`Status`, `Session`, `DroppedLines`, `MaxLines`, `MaxBytes`) and `log_batch` (`Lines`, each with `Id`, `Text`, nullable `TimestampMs`, and `Truncated`). IDs order lines within the session; identical text can occur on multiple distinct lines. The initial tail is bounded to 1–10,000 lines and defaults to 10,000. Retention and byte limits can return fewer lines. Each batch contains at most 200 lines and 256 KiB of text.

Each node shares at most four source readers across viewers. Logs also reserve the global `StatusStream.MaxSseClients` quota, without starting Traffic peer synchronization. Slow viewers do not block application logging; buffers discard old lines when needed. The UI shows disabled/access-denied, disconnected, ended and removed-source states. Failed connections retry automatically at most three times, then require **Reconnect**.

Kubernetes requires namespace-scoped `get` on `pods/log`; function ownership validation also requires `get` on `replicasets`. The demo service account includes these permissions. No central log storage is introduced.

![Live instance logs with retained-buffer filters](images/dashboard/instance-logs.png)

[Mobile log viewer](images/dashboard/instance-logs-mobile.png) · [Leader identification](images/dashboard/traffic-leader.png)

---

## 6. Jobs Overview

The jobs section uses the same SSE state payload as the function dashboard.

It shows:

- number of job configurations
- number of currently running jobs
- number of queued executions
- number of configured schedules
- image, visibility, dependencies, resources, schedules, and running job details when available

If no job configuration is loaded, the section displays an empty state.

The **Running** count includes only executions whose status is `Running`.
Pending and finished executions remain visible in the details table; `Succeeded`
and `Failed` entries are retained until their configured TTL expires. Retaining
finished entries does not occupy parallel job slots or keep their dependencies
awake. See [job concurrency and retention](jobs.md#7-concurrency-and-scaling).

The **Queued** count is the `QueueLength` of the job status: executions accepted
but not created yet, because they wait for a parallel job slot, their dependencies
or a retry after a failed creation.

---

## Data inventory

![Live file inventory with TTL and exact sizes](images/dashboard/data.png)

Select **Set** or **Files** on the map and search by key prefix. The global inventory is under **Views → Data**. The table shows stable key ordering, remaining TTL, exact expiration time and, for files, the size in bytes. **Persistent** means no expiration; **Expires soon** marks the next 60 seconds. New or changed metadata is briefly highlighted. The summary shows all visible set/file counts, known file volume and upcoming expirations; it is independent of the prefix filter.

Only keys, expiration and file sizes are transmitted. The dashboard never fetches set values, file contents, hashes or filenames. Internal offload files and technical TTL keys are excluded. An unreadable file size appears as **Unknown** and is excluded from the volume total.

```http
GET /status-data-stream?kind=files&prefix=report&limit=100
Accept: text/event-stream
```

The endpoint emits `data_state` snapshots with `Kind`, `ServerTimeMs`, `Entries`, `NextCursor`, `TotalCount`, `Summary` and `RefreshIntervalMs`. Each entry contains `Id`, nullable `ExpiresAtMs` (Unix milliseconds), and nullable `SizeBytes`. Use `after=<NextCursor>` for the next page; `limit` defaults to 100 and accepts 1–500. The cursor is an exclusive key boundary, so deleting its key does not invalidate it. Return to the first page to see new keys before that boundary.

Snapshots use the node's locally applied Raft state and share one lazily refreshed metadata projection at `StatusStream.StateIntervalMilliseconds`. A freshly committed change may take an additional replication interval to reach a follower. Short-lived keys created and removed between snapshots may never appear. This inventory is not an audit log. The browser computes TTL countdowns using the server clock and labels disconnected inventory as stale.

By default, metadata follows `Data:DefaultVisibility` and the existing internal-request policy. To let dashboard visitors inspect metadata while keeping `/data` private, explicitly enable:

```bash
SlimFaas__ExposeDataMetadata=true
```

This option grants access only to the metadata stream. Value/document read, write and delete permissions still follow `/data` configuration. `SlimFaas:EnableFront=false` disables the dashboard access override; the metadata API then follows the existing `/data` visibility and internal-request policy. Disallowed access or ports return 404; invalid queries return 400; the shared status/metadata SSE client limit returns 429. An open Data view uses two SSE slots (status and metadata); allow at least two per viewer when setting a client limit. Permanent metadata access failures stop automatic reconnection; transient failures use bounded exponential retries and offer a Retry action.

---

## 7. Main Backend Endpoints Used by the UI

| Endpoint | Method | Used for |
|---|---:|---|
| `/status-functions-stream` | `GET` | Main SSE stream for the live dashboard |
| `/status-data-stream` | `GET` | Paginated metadata-only SSE inventory |
| `/status-functions` | `GET` | Function status list API |
| `/status-function/{functionName}` | `GET` | Status for one function |
| `/wake-function/{functionName}` | `POST` | Wake one function |
| `/wake-functions` | `POST` | Wake all functions |
| `/internal/activity-events` | `GET` | Internal peer activity synchronization |

---

## 8. Configuration in `appsettings.json`

SlimFaas configuration is read from the `SlimFaas` section in `appsettings.json`.

The same values can be overridden with environment variables. For .NET configuration, use `__` to represent nested keys. For example:

```bash
SlimFaas__EnableFront=false
SlimFaas__StatusStream__StateIntervalMilliseconds=2000
```

### SlimFaas UI and Dashboard Settings

| appsettings.json key | Environment variable | Default value | Description |
|---|---|---:|---|
| `SlimFaas:ExposeLogs` | `SlimFaas__ExposeLogs` | `false` | Allow dashboard visitors to stream managed instance output when the front is enabled. |
| `SlimFaas:ExposeDataMetadata` | `SlimFaas__ExposeDataMetadata` | `false` | Allow dashboard visitors to view keys, expiry and sizes independently of data value access. |
| `SlimFaas:EnableFront` | `SlimFaas__EnableFront` | `true` | Enables dashboard/network front features. When disabled, activity tracking and peer sync are disabled and the UI shows a disabled-front message. |
| `SlimFaas:StatusStream:StateIntervalMilliseconds` | `SlimFaas__StatusStream__StateIntervalMilliseconds` | `1000` | Interval between periodic SSE state snapshots. Must be greater than `0`. |
| `SlimFaas:StatusStream:QueueLengthsCacheMilliseconds` | `SlimFaas__StatusStream__QueueLengthsCacheMilliseconds` | `1000` | Cache duration for queue length reads used by state snapshots. `0` disables this cache. |
| `SlimFaas:StatusStream:JobsCacheMilliseconds` | `SlimFaas__StatusStream__JobsCacheMilliseconds` | `1000` | Cache duration for job status snapshots. `0` disables this cache. |
| `SlimFaas:StatusStream:PeerSyncIntervalMilliseconds` | `SlimFaas__StatusStream__PeerSyncIntervalMilliseconds` | `500` | Interval between activity scrapes from peer SlimFaas nodes. Must be greater than `0`. |
| `SlimFaas:StatusStream:PeerSyncInitialDelayMilliseconds` | `SlimFaas__StatusStream__PeerSyncInitialDelayMilliseconds` | `500` | Initial delay before the first peer activity scrape. |
| `SlimFaas:StatusStream:MaxSseClients` | `SlimFaas__StatusStream__MaxSseClients` | `0` | Maximum concurrent SSE clients per SlimFaas pod. `0` means unlimited. |
| `SlimFaas:StatusStream:SubscriberChannelCapacity` | `SlimFaas__StatusStream__SubscriberChannelCapacity` | `10000` | Bounded channel capacity per SSE subscriber for live activity events. Must be greater than `0`. |
| `SlimFaas:StatusStream:RecentActivityLimit` | `SlimFaas__StatusStream__RecentActivityLimit` | `1000` | Maximum recent activity events retained in memory for snapshots and peer sync. Must be greater than `0`. |
| `SlimFaas:StatusStream:KnownIdsLimit` | `SlimFaas__StatusStream__KnownIdsLimit` | `10000` | Maximum event IDs retained for peer de-duplication. Must be greater than `0`. |
| `SlimFaas:StatusStream:MaxLiveEventsPerSecond` | `SlimFaas__StatusStream__MaxLiveEventsPerSecond` | `0` | Maximum live events broadcast per second per SlimFaas pod. `0` disables rate limiting. |
| `SlimFaas:StatusStream:LiveEventSamplingRatio` | `SlimFaas__StatusStream__LiveEventSamplingRatio` | `1.0` | Ratio of live activity events broadcast to SSE clients. `1.0` sends all, `0` sends none. Stored events and peer sync are not sampled. |
| `SlimFaas:StatusStream:LiveActivityBatchSize` | `SlimFaas__StatusStream__LiveActivityBatchSize` | `100` | Maximum live activity events grouped in one `activity_batch` SSE frame. Must be greater than `0`. |

`StatusStream` is optional in `appsettings.json`. If the section is missing, SlimFaas uses the default values above.

## 9. Example Kubernetes Environment Overrides

```yaml
env:
  - name: SlimFaas__EnableFront
    value: "true"
  - name: SlimFaas__StatusStream__StateIntervalMilliseconds
    value: "1000"
  - name: SlimFaas__StatusStream__PeerSyncIntervalMilliseconds
    value: "500"
  - name: SlimFaas__StatusStream__MaxSseClients
    value: "100"
  - name: SlimFaas__StatusStream__MaxLiveEventsPerSecond
    value: "500"
  - name: SlimFaas__StatusStream__LiveActivityBatchSize
    value: "100"
```

Use lower intervals for more reactive dashboards and higher intervals for lower backend load. In high-traffic clusters, prefer setting `MaxLiveEventsPerSecond`, `LiveEventSamplingRatio`, and `LiveActivityBatchSize` instead of disabling the front entirely.


## Scaling diagnostics and playground

Select a managed function on the map and open **Scale**. You can also use **Views → Scaling** or **Inspect scaling and open playground** in its Overview details. A direct link can select a function: `/#/live/scaling?function=worker`.

![Live scaling diagnostics and a read-only eight-replica preview in the native demo](images/dashboard/scaling-desktop.png)

The live view distinguishes ready replicas, the orchestrator’s requested count, the raw metric target, policy/stabilization results and the final decision. For `jobs_pending = 73` and threshold `10`, the raw target is eight; the default first scale-up permits four. An accepted request means the orchestrator accepted the target, not that four replicas are ready.

Each trigger shows its source, query, value, threshold and state. An absent or invalid observation displays `—`, never zero. `NotEvaluated` identifies triggers intentionally skipped by the real cycle, including local metrics at zero. During dependency waits, observed triggers can show their raw target while policy and stabilization steps remain unevaluated. Reasons explain inactivity, HTTP/schedule demand, dependency readiness, disabled external wake-up, invalid signals, policies, stabilization and reported infrastructure blocks. The inactivity countdown alone is not a promise to scale down: other gates can retain capacity.

The journal records changes in target, application status, trigger/source state and decision reasons. It retains at most 15 minutes and 300 events per function, within a shared 8 MiB diagnostic budget. Large frames and older events can be omitted; the UI marks truncation. History is in memory, and a new leader session restarts it. It is separate from the histories used by the autoscaler.

### Try a scenario

The **Diagnostics** tab shows the live decision and its history. Open the **Playground** tab to simulate a decision. Switching tabs keeps the current function’s draft. The playground starts from the current configuration. Change the initial replica count, maximum, `ScaleFromZero`, trigger thresholds/types, configured source selection, PromQL queries or Behavior JSON, then select **Simulate next decision**. An empty simulated-value input uses collected data; entering `0` substitutes a valid zero. The result identifies substituted observations.

The server compares the current configuration and scenario using the same captured metric points, source health, HTTP/schedule context, dependency readiness and decision histories. For a value of 73, changing the threshold from 10 to 20 changes the raw target from eight to four; existing policy budgets may still hold the final target. Results show their capture time and stay fixed until another simulation. **Reset to current configuration** reloads the form without applying anything.

A simulation does not call exporters, register metrics, alter real histories or supervision metrics, wake dependencies, save annotations or send replica requests. It evaluates one decision, without predicting future dependency readiness or orchestrator success. Only already collected metrics are available: a new query cannot enable new collection. Sources must already exist in the function configuration. Existing annotations and `/debug/promql/eval` keep their behavior.

Simulation requests are limited to 64 KiB, 32 trigger overrides, 2,048 characters per query and bounded expression complexity. Two simulations can run concurrently per leader, with a five-second execution budget. Captured metric data is limited to 8 MiB per simulation; exceeding the budget returns an explicit error. Behavior overrides accept at most 16 policies per direction, with periods/stabilization up to one day. No new dashboard dependency is required.

### Streams and cluster behavior

Scaling opens the status stream with `activity=false` plus `/status-scaling-stream?function=worker`. These consume two slots in the existing SSE budget and do not activate Traffic collection. Changing the function or leaving the view cancels its stream; temporary failures reconnect with bounded retries, while permanent access errors stop reconnecting.

Diagnostics and simulations come from the leader. A follower relays requests through its configured cluster membership, using bounded HTTP responses and shared short-lived frame caching. The browser never supplies a peer URL. A leader change resets the displayed journal; unavailable data is marked and the last received decision remains visible during reconnects.

Both new public endpoints require the front to be enabled and use the existing allowed-port filter. Peer endpoints additionally require a direct connection from a SlimFaas member IP; forwarded headers do not grant peer access. Upgrade all nodes before using the new view; older peers can temporarily report that diagnostics are unavailable. No annotation migration is needed. WebSocket-only workers absent from the orchestrator’s scaling inventory have no scaling decision to inspect.
