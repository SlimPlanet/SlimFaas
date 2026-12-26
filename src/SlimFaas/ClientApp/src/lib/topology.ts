import { appendReplicaGroups, placeReplicas, type ReplicaGrid } from './replicaLayout.ts';
import type { FunctionAdmission, PodAdmission, NodeBatching } from './admission.ts';
import { scalingLabel } from './scalingSummary.ts';
import { lifecycle, nextSchedule, requestLabel, workloadRequests } from './podObservation.ts';
import { formatBytes, functionState } from './live.ts';
import type { DataSummary, FunctionStatusDetailed, JobConfigurationStatus, NetworkActivityEvent, QueueInfo, SlimFaasNodeInfo } from '../types.ts';
import type { DeadLetterSummary } from './deadLetters.ts';
import type { StreamSummary } from './streams.ts';

export interface MapNode {
  id: string; label: string; kind: 'function' | 'job' | 'slimfaas' | 'queue' | 'external' | 'stream' | 'sets' | 'files';
  lifecycle?: ReturnType<typeof lifecycle>; requestLabel?: string; scheduleLabel?: string;
  role?: SlimFaasNodeInfo['Role']; isLocal?: boolean; batching?: NodeBatching;
  admission?: PodAdmission; functionAdmission?: FunctionAdmission;
  scaling?: ReturnType<typeof scalingLabel>;
  state?: ReturnType<typeof functionState>; parent: string | null; x: number; y: number; status: string; detail: string;
  slot?: number; tile?: string;
  queueLength?: number; deadLetterCount?: number;
}
export interface MapGroup extends MapNode {
  width: number; height: number; children: MapNode[];
  grid?: ReplicaGrid; continuationOf?: string; extraReplicas?: number;
}
export interface Topology {
  groups: MapGroup[]; nodes: MapNode[]; byId: Map<string, MapNode>;
  actors: Map<string, string>; pods: Map<string, string>; sourcePods: Map<string, string>;
  width: number; height: number;
}
const CELL = 34;
const GAP = 90;
const COMPACT_WIDTH = 180;
export const nodeId = (kind: string, name: string) => `${kind}:${name}`;

/** A job queue keeps the name SlimFaas records in activity, apart from function queues. */
export const jobQueueName = (job: string) => `job:${job}`;
export const isJobQueueName = (name: string) => name.startsWith('job:');
export function jobQueues(jobs: JobConfigurationStatus[]): QueueInfo[] {
  return jobs.map(job => ({ Name: jobQueueName(job.Name), Length: job.QueueLength }));
}
/** Job queue traffic targets the job, never a function that has the same name. */
export const isJobQueueEvent = (event: NetworkActivityEvent) => event.QueueName === jobQueueName(event.Target);

export interface ObservedFunction { name: string; replicas: string[] }
/** Event-only actors keep an honest unknown inventory state until a snapshot supplies it. */
export function observedFunctions(functions: FunctionStatusDetailed[], events: NetworkActivityEvent[]): ObservedFunction[] {
  const known = new Set(functions.map(fn => fn.Name));
  const observed = new Map<string, Set<string>>();
  for (const event of events) {
    if (event.DataKind) {
      // Peer activity can precede the caller's first inventory snapshot.
      if (event.Source && event.SourcePod && !known.has(event.Source) && !['slimfaas', 'external'].includes(event.Source) &&
          !event.SourcePod.startsWith(`${event.Source}-slimfaas-job-`)) {
        const replicas = observed.get(event.Source) ?? new Set<string>();
        replicas.add(event.SourcePod); observed.set(event.Source, replicas);
      }
      continue;
    }
    if (!event.Target || event.Target.startsWith('dlq:') || event.Target.startsWith('stream:') || known.has(event.Target) || isJobQueueEvent(event) || ['slimfaas', 'external'].includes(event.Target)) continue;
    const replicas = observed.get(event.Target) ?? new Set<string>();
    if (event.TargetPod) replicas.add(event.TargetPod);
    observed.set(event.Target, replicas);
  }
  return [...observed].sort(([a], [b]) => a.localeCompare(b))
    .map(([name, replicas]) => ({ name, replicas: [...replicas].sort((a, b) => a.localeCompare(b)) }));
}

export function observedQueues(queues: QueueInfo[], events: NetworkActivityEvent[]): string[] {
  const known = new Set(queues.map(queue => queue.Name));
  return [...new Set(events.flatMap(event => event.QueueName && !known.has(event.QueueName) ? [event.QueueName] : []))]
    .sort((a, b) => a.localeCompare(b));
}

export function buildTopology(functions: FunctionStatusDetailed[], jobs: JobConfigurationStatus[], queues: QueueInfo[], slimNodes: SlimFaasNodeInfo[], observed: ObservedFunction[] = [], unknownQueues: string[] = [], deadLetters: DeadLetterSummary[] = [], streams: StreamSummary[] = [], dataSummary: DataSummary | null = null, previous?: Topology): Topology {
  const extra: MapGroup[] = [];
  const groups: MapGroup[] = [];
  const actors = new Map<string, string>(), pods = new Map<string, string>(), sourcePods = new Map<string, string>();
  const create = (kind: MapNode['kind'], label: string, status: string, children: Omit<MapNode, 'x' | 'y' | 'parent' | 'kind'>[], detail = '') => {
    const compact = ['queue', 'stream', 'sets', 'files'].includes(kind);
    const columns = Math.max(1, Math.ceil(Math.sqrt(children.length)));
    const group: MapGroup = { id: nodeId(kind, label), label, kind, parent: null, x: 0, y: 0, status, detail,
      width: compact ? COMPACT_WIDTH : Math.max(260, columns * CELL + 60), height: compact ? 104 : Math.max(150, Math.ceil((kind === 'function' || kind === 'job' ? Math.max(1, children.length) : children.length) / columns) * CELL + 160), children: [] };
    group.children = children.map((child, i) => ({ ...child, kind, parent: group.id,
      x: 30 + i % columns * CELL, y: 125 + Math.floor(i / columns) * CELL }));
    groups.push(group);
    if (!['queue', 'sets', 'files'].includes(kind)) actors.set(label, group.id);
    return group;
  };
  for (const job of [...jobs].sort((a, b) => a.Name.localeCompare(b.Name))) {
    const runs = [...job.RunningJobs].sort((a, b) => a.Name.localeCompare(b.Name));
    const group = create('job', job.Name, `${runs.filter(r => r.Status === 'Running').length} running`, runs.map(r => ({
      id: nodeId('run', r.Name), label: r.Name, status: r.Lifecycle ?? r.Status, lifecycle: lifecycle(r.Status, r.Lifecycle, true), detail: r.ElementId,
    })), job.Image);
    group.scheduleLabel = nextSchedule(job.Schedules);
    for (const child of group.children) sourcePods.set(child.label, child.id);
  }
  create('external', 'external', 'People and external systems', [], 'External callers');
  create('slimfaas', 'slimfaas', `${slimNodes.length} nodes · ${slimNodes.find(n => n.Role === 'Leader')?.Name ?? 'Unknown'} leader`, slimNodes.map(n => ({
    id: nodeId('node', n.Name), label: n.Name, lifecycle: lifecycle(n.Status, n.Lifecycle), requestLabel: requestLabel(n.Requests), status: `${n.Lifecycle ?? n.Status} · ${n.Role ?? 'Unknown'}`, detail: n.IsLocal ? 'Serving this dashboard' : 'SlimFaas node', role: n.Role, isLocal: n.IsLocal, batching: n.Batching,
  })));
  for (const fn of [...functions].sort((a, b) => a.Name.localeCompare(b.Name))) {
    const fnPods = [...(fn.Pods ?? [])].sort((a, b) => a.Name.localeCompare(b.Name));
    const group = create('function', fn.Name, `${functionState(fn)} · ${fn.NumberReady} / ${fn.NumberRequested} ready`, fnPods.map(p => {
      const id = nodeId('pod', `${fn.Name}/${p.Name}`);
      pods.set(`${fn.Name}/${p.Identity}`, id); pods.set(`${fn.Name}/${p.Name}`, id);
      sourcePods.set(p.Name, id);
      if (p.Identity) sourcePods.set(p.Identity, id);
      const state = lifecycle(p.Status, p.Lifecycle ?? (p.Ready ? 'Ready' : undefined));
      return { id, label: p.Name, lifecycle: state, status: state === p.Status ? state : state + ' · ' + p.Status,
        ...(p.Admission && { admission: p.Admission, functionAdmission: fn.Admission }),
        requestLabel: fn.PodType === 'WebSocket' ? undefined : requestLabel(p.Requests), detail: p.Identity };
    }), fn.PodType);
    group.state = functionState(fn);
    group.functionAdmission = fn.Admission;
    if (fn.Scaling) group.scaling = scalingLabel(fn.Scaling);
    if (fn.PodType !== 'WebSocket') group.requestLabel = requestLabel(fn.Pods ? workloadRequests(fnPods) : null);
    extra.push(...placeReplicas(group, previous, fn.Scale?.ReplicaMax ?? (fn.Admission ? 8 : 4)));
  }
  for (const fn of observed) {
    const group = create('function', fn.name, 'Observed traffic · inventory unknown', fn.replicas.map(identity => {
      const id = nodeId('observed', `${fn.name}/${identity}`);
      pods.set(`${fn.name}/${identity}`, id); sourcePods.set(identity, id);
      return { id, label: `Replica ${identity.slice(-8)}`, status: 'Observed traffic', detail: identity };
    }), 'Seen in activity; absent from this node’s current inventory');
    extra.push(...placeReplicas(group, previous, 4));
    actors.set(fn.name, group.id);
  }
  const queueLengths = new Map<string, number | undefined>(queues.map(queue => [queue.Name, queue.Length]));
  for (const name of unknownQueues) if (!queueLengths.has(name)) queueLengths.set(name, undefined);
  const summaries = new Map(deadLetters.map(summary => [summary.Function, summary]));
  for (const name of summaries.keys()) if (!queueLengths.has(name)) queueLengths.set(name, undefined);
  for (const [name, length] of [...queueLengths].sort(([a], [b]) => a.localeCompare(b))) {
    const dlq = summaries.get(name);
    const status = length === undefined ? 'Queue length unknown' : `${length} queued`;
    const group = create('queue', name, status + (dlq ? ` · DLQ ${dlq.Count} retained` : ''), [],
      dlq ? `Async queue · Dead Letter Queue · ${dlq.FunctionExists ? 'Function present' : 'Function removed'}` :
        length === undefined ? 'Seen in traffic; absent from this node’s inventory' : '');
    group.queueLength = length; group.deadLetterCount = dlq?.Count;
    if (dlq) actors.set(`dlq:${name}`, group.id);
  }
  for (const stream of streams) {
    const group = create('stream', stream.Name, `${stream.RetainedMessageCount} retained · ${stream.VisibleFunctionCount} visible functions`, [],
      `Stream · ${stream.Visibility} · ${stream.MaxAgeSeconds}s / ${stream.MaxLength} messages · revision ${stream.Revision}`);
    actors.set(`stream:${stream.Name}`, group.id);
  }

  for (const kind of ['sets', 'files'] as const) {
    const count = dataSummary ? kind === 'sets' ? dataSummary.Sets : dataSummary.Files : null;
    const bytes = dataSummary ? kind === 'sets' ? dataSummary.SetBytes : dataSummary.FileBytes : null;
    const unknown = kind === 'files' ? dataSummary?.UnknownFileSizes ?? 0 : 0;
    create(kind, kind === 'sets' ? 'Set' : 'Files', count === null ? 'Metadata unavailable' :
      `${count} items · ${unknown ? '≥ ' : ''}${formatBytes(bytes)}`, [],
      `Logical ${kind} store · unexpired public API entries` + (unknown ? ` · ${unknown} unknown file sizes` : ''));
  }

  const bounds = layoutGroups(groups);
  if (extra.length) appendReplicaGroups(groups, extra, previous, bounds);
  for (const group of groups) for (const child of group.children) { child.x += group.x; child.y += group.y; }
  // Continuations are visual only. Selection, routing and search still use one actor per function.
  const nodes = groups.flatMap(g => g.continuationOf ? g.children : [g, ...g.children]);
  const byId = new Map(nodes.map(n => [n.id, n]));
  for (const tile of extra) byId.set(tile.id, tile);
  return { groups, nodes, byId, actors, pods, sourcePods, ...bounds };
}

/** Column counts from the hub outwards. Full pyramids hold 3 + 5 + … + (2k + 1) = k(k + 2). */
export function pyramidColumns(count: number): number[] {
  if (!count) return [];
  if (count < 4) return [count];
  if (count === 4) return [1, 3];
  if (count < 7) return [2, count - 2];
  // Switch when the next full pyramid is closer than the current one.
  const capacity = (k: number) => k * (k + 2);
  let columns = 2;
  while (2 * count > capacity(columns) + capacity(columns + 1)) columns++;
  const sizes = Array.from({ length: columns }, (_, i) => 3 + i * 2);
  const delta = count - capacity(columns);
  // Adjust from the base, keeping the three-box tip and strictly increasing heights.
  for (let i = 0; i < Math.abs(delta); i++) sizes[columns - 1 - i % (columns - 1)] += Math.sign(delta);
  return sizes;
}

function layoutGroups(groups: MapGroup[]) {
  // Lay out relative to the hub, then translate the whole drawing into positive map coordinates.
  const pairGap = 28;
  const hub = groups.find(group => group.kind === 'slimfaas')!;
  const external = groups.find(group => group.kind === 'external')!;
  const stores = groups.filter(group => group.kind === 'sets' || group.kind === 'files');
  const centerWidth = Math.max(hub.width, stores[0].width * 2 + pairGap);
  hub.x = -hub.width / 2;
  hub.y = -hub.height / 2;
  external.x = -external.width / 2;
  external.y = hub.y - GAP - external.height;
  const placeCentralRows = (items: MapGroup[], top: number) => {
    const columns = Math.min(2, items.length);
    items.forEach((group, i) => {
      group.x = -(columns * group.width + (columns - 1) * pairGap) / 2 + i % columns * (group.width + pairGap);
      group.y = top + Math.floor(i / columns) * (group.height + pairGap);
    });
  };
  placeCentralRows(stores, hub.height / 2 + GAP);
  placeCentralRows(groups.filter(group => group.kind === 'stream').sort((a, b) => a.label.localeCompare(b.label)),
    stores[0].y + stores[0].height + GAP);

  const queues = new Map(groups.filter(group => group.kind === 'queue').map(group => [group.label, group]));
  for (const kind of ['job', 'function'] as const) {
    const jobs = kind === 'job';
    const workloads = groups.filter(group => group.kind === kind).sort((a, b) => a.label.localeCompare(b.label));
    const inner = centerWidth / 2 + GAP;
    const place = (group: MapGroup, offset: number, y: number) => {
      group.x = jobs ? -offset - group.width : offset;
      group.y = y - group.height / 2;
    };
    let offset = inner, start = 0, bottom = 0;
    for (const size of pyramidColumns(workloads.length)) {
      const column = workloads.slice(start, start + size);
      const height = column.reduce((sum, group) => sum + group.height, 0) + GAP * (size - 1);
      let top = -height / 2;
      bottom = Math.max(bottom, height / 2);
      // Reserve the queue slot even while empty so traffic does not shift the column.
      const workloadOffset = offset + COMPACT_WIDTH + pairGap;
      for (const workload of column) {
        const y = top + workload.height / 2;
        place(workload, workloadOffset, y);
        const queue = queues.get(jobs ? jobQueueName(workload.label) : workload.label);
        if (queue) {
          place(queue, offset, y);
          queues.delete(queue.label);
        }
        top += workload.height + GAP;
      }
      offset = workloadOffset + Math.max(...column.map(group => group.width)) + GAP;
      start += size;
    }
    // Unpaired queues (including retained DLQs) do not change the workload counts.
    const orphaned = [...queues.values()].filter(queue => isJobQueueName(queue.label) === jobs);
    const columns = Math.ceil(Math.sqrt(orphaned.length));
    orphaned.forEach((queue, i) => place(queue, inner + i % columns * (queue.width + pairGap),
      bottom + GAP + queue.height / 2 + Math.floor(i / columns) * (queue.height + pairGap)));
  }
  const left = Math.min(...groups.map(group => group.x));
  const top = Math.min(...groups.map(group => group.y));
  for (const group of groups) {
    group.x += GAP / 2 - left;
    group.y += GAP / 2 - top;
  }
  return {
    width: Math.max(...groups.map(group => group.x + group.width)) + GAP / 2,
    height: Math.max(...groups.map(group => group.y + group.height)) + GAP / 2,
  };
}

export function resolveSource(topology: Topology, actor: string, pod: string | null): string {
  if (pod) {
    const resolved = topology.sourcePods.get(pod);
    if (resolved) return resolved;
    const separator = pod.lastIndexOf('-slimfaas-job-');
    const jobId = nodeId('job', pod.slice(0, separator));
    if (separator > 0 && topology.byId.has(jobId)) return jobId;
  }
  return topology.actors.get(actor) ?? 'external:external';
}

/** A job queue delivers to the execution once the snapshot lists it, otherwise to its job group. */
function jobTarget(topology: Topology, event: NetworkActivityEvent): string | undefined {
  const run = event.TargetPod ? nodeId('run', event.TargetPod) : null;
  if (run && topology.byId.has(run)) return run;
  const job = nodeId('job', event.Target);
  return topology.byId.has(job) ? job : undefined;
}

export function eventPath(topology: Topology, event: NetworkActivityEvent): string[] {
  const slim = topology.byId.has(nodeId('node', event.NodeId)) ? nodeId('node', event.NodeId) : 'slimfaas:slimfaas';
  const source = event.Source === 'slimfaas' && !event.SourcePod ? slim : resolveSource(topology, event.Source, event.SourcePod);
  const target = event.Target === 'slimfaas' ? slim : isJobQueueEvent(event) ? jobTarget(topology, event) ?? slim
    : (event.TargetPod && topology.pods.get(`${event.Target}/${event.TargetPod}`)) || topology.actors.get(event.Target) || slim;
  const queue = nodeId('queue', event.QueueName ?? event.Target);
  let path: string[];
  if (event.DataKind) {
    const store = nodeId(event.DataKind, event.DataKind === 'sets' ? 'Set' : 'Files');
    path = event.Type === 'data_request' ? [source, slim] : event.Type === 'data_access' &&
      event.DataStatusCode !== null && event.DataStatusCode !== undefined && event.DataStatusCode < 400 ? [slim, store] : [];
  }
  else if (event.StreamName) {
    const stream = nodeId('stream', event.StreamName);
    if (!topology.byId.has(stream)) return [];
    const destination = (event.TargetPod && topology.pods.get(`${event.Target}/${event.TargetPod}`)) || topology.actors.get(event.Target);
    path = event.Type === 'stream_append' ? [source, slim, stream] :
      event.Type === 'stream_delivery' ? destination ? [stream, destination] : [] :
      isStreamAck(event) ? [source, stream] : [];
  }
  else if (event.Type === 'dead_lettered' || event.Type === 'dead_letter_requeued') path = [queue];
  else if (['dead_letter_deleted', 'dead_letter_expired', 'dead_letter_evicted'].includes(event.Type)) path = [];
  else if (event.Type === 'request_in') path = [source, slim];
  else if (event.Type === 'enqueue') path = [source, slim, queue];
  else if (event.Type === 'dequeue' || (event.Type === 'request_out' && event.QueueName)) path = [queue, target];
  else if (event.Type === 'response' || event.Type === 'request_end') path = event.QueueName
    ? [event.Target === 'slimfaas' ? source : target, queue]
    : event.Target === 'slimfaas' ? [slim, source] : [target, slim];
  else if (event.Type === 'request_waiting' || event.Type === 'request_started') path = [slim];
  else if (event.Type === 'request_out' || event.Type === 'event_publish') path = event.Target === 'slimfaas' ? [source, slim] : [slim, target];
  else path = [source, slim, target];
  return path.filter((id, i) => topology.byId.has(id) && (i === 0 || id !== path[i - 1]));
}

export function isStreamAck(event: NetworkActivityEvent): boolean {
  return event.Type === 'stream_ack' || event.Type === 'stream_target_ack';
}

export function selectedEvent(topology: Topology, event: NetworkActivityEvent, selected: string | null): boolean {
  if (!selected) return true;
  if (event.Type.startsWith('dead_letter') &&
    (selected === nodeId('queue', event.QueueName ?? '') || selected === nodeId('function', event.QueueName ?? ''))) return true;
  if (event.StreamName) {
    const fn = event.StreamFunction ?? (event.Type === 'stream_delivery' ? event.Target : isStreamAck(event) ? event.Source : null);
    if (selected === nodeId('stream', event.StreamName) || fn && selected === nodeId('function', fn) ||
      event.Type === 'stream_delivery' && !!event.TargetPod && selected === topology.pods.get(`${event.Target}/${event.TargetPod}`)) return true;
  }
  if (event.DataKind && selected === nodeId(event.DataKind, event.DataKind === 'sets' ? 'Set' : 'Files')) return true;
  const caller = resolveSource(topology, event.Source, event.SourcePod);
  if (caller === selected || topology.byId.get(caller)?.parent === selected) return true;
  if (['request_waiting', 'request_started'].includes(event.Type) && topology.actors.get(event.Target) === selected) return true;
  return eventPath(topology, event).some(id => id === selected || topology.byId.get(id)?.parent === selected);
}

export function filterNodes(topology: Topology, search: string) {
  const query = search.trim().toLowerCase();
  if (!query) return topology.nodes;
  const exact: MapNode[] = [];
  const matches: MapNode[] = [];
  for (const node of topology.nodes) {
    if (node.label.toLowerCase() === query) exact.push(node);
    else if (`${node.label} ${node.detail} ${node.kind}`.toLowerCase().includes(query)) matches.push(node);
  }
  return exact.concat(matches);
}
