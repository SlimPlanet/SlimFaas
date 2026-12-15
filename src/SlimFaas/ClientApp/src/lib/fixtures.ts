import type { FunctionStatusDetailed, JobConfigurationStatus, NetworkActivityEvent } from '../types.ts';
import { jobQueueName } from './topology.ts';

// Synthetic opaque tokens for visual fixtures; production tokens are keyed on the server.
export const fixtureIdentity = (index: number) => `id_${index.toString(16).padStart(64, '0')}`;

export function makeFixtures(replicas = 6, executions = 4) {
  const functions: FunctionStatusDetailed[] = [{
    Name: 'fibonacci1', NumberReady: replicas, NumberRequested: replicas, PodType: 'Deployment', Visibility: 'Public', Trust: 'Trusted',
    ReplicasMin: 0, ReplicasAtStart: 1, TimeoutSecondBeforeSetReplicasMin: 10, NumberParallelRequest: 10000, NumberParallelRequestPerPod: 10,
    Resources: { CpuRequest: '100m', CpuLimit: '500m', MemoryRequest: '64Mi', MemoryLimit: '256Mi' },
    Schedule: null, Scale: null, Retry: null, SubscribeEvents: [], PathsStartWithVisibility: [], DependsOn: [],
    Pods: Array.from({ length: replicas }, (_, i) => ({ Name: `fibonacci1-${String(i).padStart(5, '0')}`, Identity: fixtureIdentity(i + 1), Status: 'Running', Ready: true })),
  }];
  const jobs: JobConfigurationStatus[] = [{
    Name: 'daily-report', Image: 'ghcr.io/example/report:1.0', Visibility: 'Private', ImagesWhitelist: [], NumberParallelJob: 10000,
    Resources: null, DependsOn: ['fibonacci1'], Schedules: [],
    RunningJobs: Array.from({ length: executions }, (_, i) => ({ Name: `daily-report-slimfaas-job-${String(i).padStart(5, '0')}`, Status: 'Running', ElementId: `execution-${i}`, InQueueTimestamp: 1788868800000, StartTimestamp: 1788868801000 })),
    QueueLength: 0,
  }];
  return { functions, jobs, queues: [{ Name: 'fibonacci1', Length: 12 }], queuesWithActivity: new Set(['fibonacci1']), slimFaasReplicas: 3,
    slimFaasNodes: [0, 1, 2].map(i => ({ Name: `slimfaas-${i}`, Status: 'Running', Role: i === 1 ? 'Leader' as const : 'Follower' as const })) };
}
export function fixtureEvents(start: number, count: number, now = Date.now()): NetworkActivityEvent[] {
  return Array.from({ length: count }, (_, i) => {
    const n = start + i;
    const run = String(n % 10000).padStart(5, '0');
    return { Id: `fixture-${n}`, Type: ['request_in', 'enqueue', 'dequeue', 'request_out'][n % 4], Source: 'daily-report', Target: n % 4 === 0 ? 'slimfaas' : 'fibonacci1',
      QueueName: n % 4 === 1 || n % 4 === 2 ? 'fibonacci1' : null, TimestampMs: now, NodeId: `slimfaas-${n % 3}`,
      SourcePod: `daily-report-slimfaas-job-${run}`, TargetPod: `fibonacci1-${run}` };
  });
}

export function makeReactiveFixtures() {
  const fixture = makeFixtures(3, 2);
  const base = fixture.functions[0];
  fixture.functions.push(
    { ...base, Name: 'image-resizer', NumberReady: 0, NumberRequested: 0, Pods: [] },
    { ...base, Name: 'invoice-parser', NumberReady: 0, NumberRequested: 2, Pods: [{ Name: 'invoice-parser-0', Identity: fixtureIdentity(101), Ready: false, Status: 'Pending' }] },
    { ...base, Name: 'report-renderer', NumberReady: 1, NumberRequested: 3, Pods: [{ Name: 'report-renderer-0', Identity: fixtureIdentity(102), Ready: true, Status: 'Running' }] },
  );
  return fixture;
}

export const speechDeployments = ['smartguide-api-text-to-speech', 'smartguide-api-text-to-speech-gemini25flash', 'smartguide-api-text-to-speech-piper'];

export function makeSpeechFunctions(): FunctionStatusDetailed[] {
  const base = makeFixtures(0, 0).functions[0];
  return speechDeployments.map((Name, index) => ({
    ...base, Name, NumberReady: index + 1, NumberRequested: index + 1,
    Pods: Array.from({ length: index + 1 }, (_, replica) => ({
      Name: `${Name}-7c854fd7f6-${String(replica).padStart(5, '0')}`,
      Identity: fixtureIdentity(100 * (index + 1) + replica), Status: 'Running', Ready: true,
    })),
  }));
}

/** A rolling deployment alongside a scheduled job, with observed pod requests. */
export function makeObservationFixture(replicas = 4, executions = 5) {
  const fixture = makeFixtures(replicas, executions);
  const request = (CpuMillis: number, mib: number) => ({ CpuMillis, MemoryBytes: mib * 1048576, KnownPods: 1, UnknownPods: 0 });
  const states = ['Starting', 'Ready', 'Terminating', 'Crash'];
  const phases = ['Starting', 'Running', 'Finishing', 'Succeeded', 'Failed'];
  const fn = fixture.functions[0];
  (fn.Pods ?? []).forEach((pod, i) => Object.assign(pod, { Lifecycle: states[i % states.length],
    Status: ['Pending', 'Running', 'Running', 'CrashLoopBackOff'][i % states.length],
    Ready: i % states.length === 1, Requests: request(250, 128) }));
  fn.NumberReady = (fn.Pods ?? []).filter(pod => pod.Ready).length;
  const job = fixture.jobs[0];
  const next = Math.floor(Date.now() / 1000) + 3600;
  job.Schedules = [next + 7200, next].map((time, i) => ({ Id: 'schedule-' + i, Image: job.Image,
    Schedule: '0 * * * *', NextExecutionTimestamp: time, Resources: null, DependsOn: null }));
  let activeRuns = 0;
  job.RunningJobs.forEach((run, i) => {
    const phase = phases[i % phases.length];
    run.Lifecycle = phase;
    run.Status = phase === 'Starting' ? 'Pending' : phase === 'Finishing' ? 'Running' : phase;
    if (phase !== 'Succeeded' && phase !== 'Failed') { run.Requests = request(500, 256); activeRuns++; }
  });
  const slimFaasNodes = fixture.slimFaasNodes.map(node => ({ ...node, Lifecycle: 'Ready', Requests: request(100, 64) }));
  const requests = { CpuMillis: replicas * 250 + activeRuns * 500 + slimFaasNodes.length * 100,
    MemoryBytes: (replicas * 128 + activeRuns * 256 + slimFaasNodes.length * 64) * 1048576,
    KnownPods: replicas + activeRuns + slimFaasNodes.length, UnknownPods: 0 };
  return { ...fixture, slimFaasNodes, requests };
}

/** One replica and one execution per workload, with independently addressable queue pairs. */
export function makePyramidFixture(count = 15) {
  const { functions: [fn], jobs: [job], slimFaasNodes } = makeFixtures(1, 1);
  const digits = Math.max(2, String(count).length);
  const number = (i: number) => String(i + 1).padStart(digits, '0');
  const functions = Array.from({ length: count }, (_, i) => {
    const Name = 'worker-' + number(i);
    return { ...fn, Name, Pods: [{ ...fn.Pods![0], Name: Name + '-0', Identity: fixtureIdentity(i + 1) }] };
  });
  const jobs = Array.from({ length: count }, (_, i) => {
    const Name = 'batch-' + number(i);
    return { ...job, Name, RunningJobs: [{ ...job.RunningJobs[0], Name: Name + '-slimfaas-job-0' }] };
  });
  const queues = functions.map(({ Name }, i) => ({ Name, Length: i % 4 + 1 }));
  const activity: NetworkActivityEvent[] = [];
  for (let i = 0; i < count; i += 2) {
    const base = { TimestampMs: Date.now(), NodeId: 'slimfaas-0', QueueName: null };
    activity.push(
      { ...base, Id: 'in-' + i, Type: 'request_in', Source: jobs[i].Name, SourcePod: jobs[i].RunningJobs[0].Name,
        Target: 'slimfaas', TargetPod: null },
      { ...base, Id: 'out-' + i, Type: 'request_out', Source: 'slimfaas', SourcePod: null,
        Target: functions[i].Name, TargetPod: functions[i].Pods[0].Identity },
    );
  }
  return { functions, jobs, queues, queuesWithActivity: new Set(queues.map(q => q.Name)), slimFaasNodes, slimFaasReplicas: 3, activity };
}

/** Spread each wave over both pyramids. The outgoing request follows its matching job call. */
export function pyramidWave(fixture: ReturnType<typeof makePyramidFixture>, wave: number, calls = 4): NetworkActivityEvent[] {
  const count = fixture.functions.length;
  const events: NetworkActivityEvent[] = [];
  const base = { TimestampMs: Date.now(), ReceivedAt: performance.now(), NodeId: 'slimfaas-0', QueueName: null };
  const lanes = Math.min(calls, count);
  for (let lane = 0; lane < lanes; lane++) {
    const index = (wave * 7 + Math.floor(lane * count / lanes)) % count;
    const job = fixture.jobs[index], fn = fixture.functions[count - 1 - index];
    const id = `wave-${wave}-${lane}`;
    events.push(
      { ...base, Id: id, Type: 'request_in', Source: job.Name, SourcePod: job.RunningJobs[0].Name,
        Target: 'slimfaas', TargetPod: null },
      { ...base, Id: id + '-out', Type: 'request_out', CorrelationId: id, Source: 'slimfaas', SourcePod: null,
        Target: fn.Name, TargetPod: fn.Pods[0].Identity },
    );
  }
  return events;
}

export type PyramidMode = 'requests' | 'mixed' | 'queues';
export const PYRAMID_INTERVAL = 350;

/** Send to one queue on each side, then deliver to its own execution or replica.
 * Five ticks leave time for even the slowest inbound animation to arrive. */
export function pyramidFrame(fixture: ReturnType<typeof makePyramidFixture>, wave: number, mode: PyramidMode) {
  const { functions, jobs, queues } = fixture;
  const calls = mode === 'mixed' ? Math.min(2, Math.ceil(jobs.length / 25)) : 4;
  const activity = mode === 'queues' ? [] : pyramidWave(fixture, wave, calls);
  if (mode === 'requests' || !jobs.length) return { jobs, queues, activity };

  const delay = 5;
  // A different stride from the direct calls visits every queue at all three demo sizes.
  const index = (tick: number) => tick * 11 % jobs.length;
  const pending = new Array<number>(jobs.length).fill(0);
  for (let tick = Math.max(0, wave - delay + 1); tick <= wave; tick++) pending[index(tick)]++;
  const base = { TimestampMs: Date.now(), ReceivedAt: performance.now(), NodeId: 'slimfaas-0', Source: 'slimfaas', SourcePod: null };
  const send = (tick: number, type: 'enqueue' | 'dequeue') => {
    const job = jobs[index(tick)], fn = functions[index(tick)];
    for (const [target, queue, pod] of [
      [job.Name, jobQueueName(job.Name), job.RunningJobs[0].Name],
      [fn.Name, fn.Name, fn.Pods[0].Identity],
    ]) {
      const element = `${queue}-${tick}`;
      activity.push({ ...base, Id: `${type}-${element}`, ElementId: element, Type: type,
        Target: target, QueueName: queue, TargetPod: type === 'dequeue' ? pod : null });
    }
  };
  send(wave, 'enqueue');
  if (wave >= delay) send(wave - delay, 'dequeue');
  return {
    activity,
    jobs: jobs.map((job, i) => ({ ...job, QueueLength: pending[i] })),
    queues: queues.map((queue, i) => ({ ...queue, Length: pending[i] })),
  };
}
