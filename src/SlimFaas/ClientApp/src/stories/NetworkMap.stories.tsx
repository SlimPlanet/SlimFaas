import { fixtureIdentity, makePyramidFixture, pyramidWave } from '../lib/fixtures';
import type { Meta, StoryObj } from '@storybook/react';
import React from 'react';
import NetworkMap from '../components/NetworkMap';
import type { FunctionStatusDetailed, JobConfigurationStatus, QueueInfo, NetworkActivityEvent } from '../types';

const now = Date.now();

const FUNCTIONS: FunctionStatusDetailed[] = [
  {
    Name: 'fibonacci1', NumberReady: 2, NumberRequested: 2,
    PodType: 'Deployment', Visibility: 'Public', Trust: 'Trusted',
    ReplicasMin: 0, ReplicasAtStart: 2, TimeoutSecondBeforeSetReplicasMin: 10,
    NumberParallelRequest: 10, NumberParallelRequestPerPod: 10,
    Resources: { CpuRequest: '10m', CpuLimit: '50m', MemoryRequest: '96Mi', MemoryLimit: '96Mi' },
    Schedule: null, Scale: null, Retry: null, SubscribeEvents: [], PathsStartWithVisibility: [],
    DependsOn: [], Pods: [
      { Name: 'fib1-pod-0', Status: 'Running', Ready: true, Identity: fixtureIdentity(1) },
      { Name: 'fib1-pod-1', Status: 'Running', Ready: true, Identity: fixtureIdentity(2) },
    ],
  },
  {
    Name: 'fibonacci2', NumberReady: 1, NumberRequested: 1,
    PodType: 'Deployment', Visibility: 'Public', Trust: 'Trusted',
    ReplicasMin: 0, ReplicasAtStart: 1, TimeoutSecondBeforeSetReplicasMin: 8,
    NumberParallelRequest: 2, NumberParallelRequestPerPod: 10,
    Resources: { CpuRequest: '10m', CpuLimit: '50m', MemoryRequest: '96Mi', MemoryLimit: '96Mi' },
    Schedule: null, Scale: null, Retry: null, SubscribeEvents: [], PathsStartWithVisibility: [],
    DependsOn: ['fibonacci1'], Pods: [
      { Name: 'fib2-pod-0', Status: 'Running', Ready: true, Identity: fixtureIdentity(3) },
    ],
  },
  {
    Name: 'kafka', NumberReady: 0, NumberRequested: 0,
    PodType: 'Deployment', Visibility: 'Public', Trust: 'Trusted',
    ReplicasMin: 0, ReplicasAtStart: 1, TimeoutSecondBeforeSetReplicasMin: 300,
    NumberParallelRequest: 10, NumberParallelRequestPerPod: 10,
    Resources: null, Schedule: null, Scale: null, Retry: null, SubscribeEvents: [],
    PathsStartWithVisibility: [], DependsOn: [], Pods: [],
  },
  {
    Name: 'mysql', NumberReady: 1, NumberRequested: 1,
    PodType: 'StatefulSet', Visibility: 'Public', Trust: 'Trusted',
    ReplicasMin: 0, ReplicasAtStart: 1, TimeoutSecondBeforeSetReplicasMin: 8,
    NumberParallelRequest: 10, NumberParallelRequestPerPod: 10,
    Resources: { CpuRequest: '300m', CpuLimit: '600m', MemoryRequest: '512Mi', MemoryLimit: '1Gi' },
    Schedule: null, Scale: null, Retry: null, SubscribeEvents: [], PathsStartWithVisibility: [],
    DependsOn: [], Pods: [
      { Name: 'mysql-0', Status: 'Running', Ready: true, Identity: fixtureIdentity(5) },
    ],
  },
  {
    Name: 'ws-handler', NumberReady: 2, NumberRequested: 2,
    PodType: 'WebSocket', Visibility: 'Public', Trust: 'Trusted',
    ReplicasMin: 0, ReplicasAtStart: 2, TimeoutSecondBeforeSetReplicasMin: 0,
    NumberParallelRequest: 10, NumberParallelRequestPerPod: 10,
    Resources: null, Schedule: null, Scale: null, Retry: null,
    SubscribeEvents: [{ Name: 'chat', Visibility: 'Public' }],
    PathsStartWithVisibility: [], DependsOn: [],
    Pods: [
      { Name: 'ws-aaa', Status: 'Running', Ready: true, Identity: 'aaa' },
      { Name: 'ws-bbb', Status: 'Running', Ready: true, Identity: 'bbb' },
    ],
  },
];

const QUEUES: QueueInfo[] = [
  { Name: 'fibonacci1', Length: 3 },
  { Name: 'fibonacci2', Length: 0 },
  { Name: 'kafka', Length: 12 },
  { Name: 'mysql', Length: 0 },
  { Name: 'ws-handler', Length: 1 },
];

const JOBS: JobConfigurationStatus[] = [
  {
    Name: 'daily-report',
    Visibility: 'Private',
    Image: 'ghcr.io/slimplanet/report:latest',
    ImagesWhitelist: ['ghcr.io/slimplanet/*'],
    NumberParallelJob: 2,
    Resources: null,
    DependsOn: ['mysql'],
    Schedules: [
      { Id: 'schedule-1', Schedule: '0 7 * * *', Image: 'ghcr.io/slimplanet/report:latest', NextExecutionTimestamp: Math.floor(Date.now() / 1000) + 3600, Resources: null, DependsOn: ['mysql'] },
    ],
    RunningJobs: [
      { Name: 'daily-report-slimfaas-job-a1', Status: 'Running', ElementId: 'job-1', InQueueTimestamp: now - 30_000, StartTimestamp: now - 20_000 },
      { Name: 'daily-report-slimfaas-job-b2', Status: 'Pending', ElementId: 'job-2', InQueueTimestamp: now - 18_000, StartTimestamp: now - 5_000 },
    ],
    QueueLength: 2,
  },
  {
    Name: 'image-cleanup',
    Visibility: 'Public',
    Image: 'ghcr.io/slimplanet/cleanup:latest',
    ImagesWhitelist: ['ghcr.io/slimplanet/*'],
    NumberParallelJob: 1,
    Resources: null,
    DependsOn: [],
    Schedules: [],
    RunningJobs: [],
    QueueLength: 0,
  },
];

const ACTIVITY: NetworkActivityEvent[] = [
  { Id: 'evt-1', Type: 'request_in', Source: 'external', Target: 'slimfaas', QueueName: null, TimestampMs: now - 5000, NodeId: 'slimfaas-0', SourcePod: fixtureIdentity(50), TargetPod: null },
  { Id: 'evt-2', Type: 'enqueue', Source: 'slimfaas', Target: 'fibonacci1', QueueName: 'fibonacci1', TimestampMs: now - 4500, NodeId: 'slimfaas-0', SourcePod: fixtureIdentity(50), TargetPod: null },
  { Id: 'evt-3', Type: 'dequeue', Source: 'slimfaas', Target: 'fibonacci1', QueueName: 'fibonacci1', TimestampMs: now - 3000, NodeId: 'slimfaas-1', SourcePod: null, TargetPod: fixtureIdentity(1) },
  { Id: 'evt-4', Type: 'request_in', Source: 'external', Target: 'slimfaas', QueueName: null, TimestampMs: now - 2000, NodeId: 'slimfaas-1', SourcePod: fixtureIdentity(3), TargetPod: null },
  { Id: 'evt-5', Type: 'request_out', Source: 'slimfaas', Target: 'fibonacci2', QueueName: null, TimestampMs: now - 1500, NodeId: 'slimfaas-0', SourcePod: null, TargetPod: fixtureIdentity(3) },
  { Id: 'evt-6', Type: 'event_publish', Source: 'slimfaas', Target: 'ws-handler', QueueName: null, TimestampMs: now - 500, NodeId: 'slimfaas-1', SourcePod: null, TargetPod: 'aaa' },
  { Id: 'evt-7', Type: 'enqueue', Source: 'slimfaas', Target: 'daily-report', QueueName: 'job:daily-report', TimestampMs: now - 400, NodeId: 'slimfaas-0', SourcePod: null, TargetPod: null },
  { Id: 'evt-8', Type: 'dequeue', Source: 'slimfaas', Target: 'daily-report', QueueName: 'job:daily-report', TimestampMs: now - 300, NodeId: 'slimfaas-1', SourcePod: null, TargetPod: 'daily-report-slimfaas-job-b2' },
];

const JOB_TO_FUNCTION_ACTIVITY: NetworkActivityEvent[] = [
  {
    Id: 'job-call-a-in',
    Type: 'request_in',
    Source: 'daily-report',
    Target: 'slimfaas',
    QueueName: null,
    TimestampMs: now,
    NodeId: 'slimfaas-0',
    SourcePod: 'daily-report-slimfaas-job-a1',
    TargetPod: null,
  },
  {
    Id: 'job-call-a-out',
    Type: 'request_out',
    Source: 'slimfaas',
    Target: 'fibonacci1',
    QueueName: null,
    TimestampMs: now + 150,
    NodeId: 'slimfaas-0',
    SourcePod: null,
    TargetPod: fixtureIdentity(1),
  },
  {
    Id: 'job-call-b-in',
    Type: 'request_in',
    Source: 'daily-report',
    Target: 'slimfaas',
    QueueName: null,
    TimestampMs: now + 300,
    NodeId: 'slimfaas-1',
    SourcePod: 'daily-report-slimfaas-job-b2',
    TargetPod: null,
  },
  {
    Id: 'job-call-b-out',
    Type: 'request_out',
    Source: 'slimfaas',
    Target: 'fibonacci2',
    QueueName: null,
    TimestampMs: now + 450,
    NodeId: 'slimfaas-1',
    SourcePod: null,
    TargetPod: fixtureIdentity(3),
  },
];

const NATIVE_LOCAL_FUNCTIONS: FunctionStatusDetailed[] = FUNCTIONS
  .filter(fn => fn.Name === 'fibonacci1')
  .map(fn => ({
    ...fn,
    NumberReady: 1,
    NumberRequested: 1,
    Pods: (fn.Pods ?? []).slice(0, 1).map(pod => ({ ...pod, Identity: fixtureIdentity(127) })),
  }));

const NATIVE_LOCAL_EXTERNAL_ACTIVITY: NetworkActivityEvent[] = [
  {
    Id: 'local-external-in',
    Type: 'request_in',
    Source: 'external',
    Target: 'slimfaas',
    QueueName: null,
    TimestampMs: now,
    NodeId: 'slimfaas-0',
    SourcePod: null,
    TargetPod: null,
  },
  {
    Id: 'local-external-out',
    Type: 'request_out',
    Source: 'slimfaas',
    Target: 'fibonacci1',
    QueueName: null,
    TimestampMs: now + 150,
    NodeId: 'slimfaas-0',
    SourcePod: null,
    TargetPod: fixtureIdentity(127),
  },
];

// Set of functions that have had queue activity (based on ACTIVITY events and non-zero queue lengths)
const FUNCTIONS_WITH_QUEUE_ACTIVITY = new Set(
  [
    ...ACTIVITY.filter(e => e.Type === 'enqueue' || e.Type === 'dequeue').map(e => e.Target),
    ...QUEUES.filter(q => q.Length > 0).map(q => q.Name),
  ]
);

const meta: Meta<typeof NetworkMap> = {
  title: 'Dashboard/NetworkMap',
  component: NetworkMap,
  parameters: { layout: 'padded' },
};
export default meta;

type Story = StoryObj<typeof NetworkMap>;

export const Default: Story = {
  name: 'With functions, queues and activity',
  args: {
    functions: FUNCTIONS,
    jobs: JOBS,
    queues: QUEUES,
    activity: ACTIVITY,
    queuesWithActivity: FUNCTIONS_WITH_QUEUE_ACTIVITY,
    slimFaasReplicas: 3,
    slimFaasNodes: [
      { Name: 'slimfaas-0', Status: 'Running' },
      { Name: 'slimfaas-1', Status: 'Running' },
      { Name: 'slimfaas-2', Status: 'Starting' },
    ],
  },
};

export const NoActivity: Story = {
  name: 'No recent activity',
  args: {
    functions: FUNCTIONS,
    jobs: JOBS,
    queues: QUEUES,
    activity: [],
    queuesWithActivity: new Set(QUEUES.filter(q => q.Length > 0).map(q => q.Name)),
    slimFaasReplicas: 3,
    slimFaasNodes: [
      { Name: 'slimfaas-0', Status: 'Running' },
      { Name: 'slimfaas-1', Status: 'Running' },
      { Name: 'slimfaas-2', Status: 'Starting' },
    ],
  },
};

export const JobToFunction: Story = {
  name: 'Parallel jobs calling functions',
  args: {
    functions: FUNCTIONS,
    jobs: JOBS,
    queues: QUEUES,
    activity: JOB_TO_FUNCTION_ACTIVITY,
    queuesWithActivity: new Set(QUEUES.filter(q => q.Length > 0).map(q => q.Name)),
    slimFaasReplicas: 2,
    slimFaasNodes: [
      { Name: 'slimfaas-0', Status: 'Running' },
      { Name: 'slimfaas-1', Status: 'Running' },
    ],
  },
};

export const NativeLocalExternalCaller: Story = {
  name: 'Native local external caller with shared loopback IP',
  args: {
    functions: NATIVE_LOCAL_FUNCTIONS,
    jobs: [],
    queues: [],
    activity: NATIVE_LOCAL_EXTERNAL_ACTIVITY,
    queuesWithActivity: new Set<string>(),
    slimFaasReplicas: 1,
    slimFaasNodes: [{ Name: 'slimfaas-0', Status: 'Running' }],
  },
};

export const Empty: Story = {
  name: 'No functions',
  args: {
    functions: [],
    jobs: [],
    queues: [],
    activity: [],
    queuesWithActivity: new Set<string>(),
    slimFaasReplicas: 1,
    slimFaasNodes: [{ Name: 'slimfaas-0', Status: 'Running' }],
  },
};

// Story with animated messages spawning over time — demonstrates enqueue/dequeue flows
export const LiveAnimation: Story = {
  name: 'Live animation (simulated)',
  render: () => {
    const [act, setAct] = React.useState<NetworkActivityEvent[]>([]);
    const [dynamicQueues, setDynamicQueues] = React.useState<QueueInfo[]>(QUEUES);
    const [liveQueueFns, setLiveQueueFns] = React.useState<Set<string>>(new Set(QUEUES.filter(q => q.Length > 0).map(q => q.Name)));
    React.useEffect(() => {
      let counter = 100;
      const fnNames = ['fibonacci1', 'fibonacci2', 'kafka', 'mysql', 'ws-handler'];
      const qLens: Record<string, number> = { fibonacci1: 3, fibonacci2: 0, kafka: 12, mysql: 0, 'ws-handler': 1 };

      const timer = setInterval(() => {
        counter++;
        const targetFn = fnNames[counter % fnNames.length];

        // Alternate between different event types to showcase all flows
        let type: string;
        const mod = counter % 8;
        if (mod === 0) {
          type = 'request_in';
        } else if (mod === 1) {
          type = 'enqueue';
          qLens[targetFn] = (qLens[targetFn] || 0) + 1;
        } else if (mod === 2) {
          type = 'dequeue';
          qLens[targetFn] = Math.max(0, (qLens[targetFn] || 0) - 1);
        } else if (mod === 3) {
          type = 'request_out';
        } else if (mod === 4) {
          type = 'event_publish';
        } else if (mod === 5) {
          type = 'request_waiting';
        } else if (mod === 6) {
          type = 'request_started';
        } else {
          type = 'request_end';
        }

        const source = type === 'request_in' ? 'external'
          : type === 'request_end' ? targetFn
          : 'slimfaas';
        const target = type === 'request_in' ? 'slimfaas' : targetFn;

        // Track queue activity
        if (type === 'enqueue' || type === 'dequeue') {
          setLiveQueueFns(prev => {
            if (prev.has(targetFn)) return prev;
            const next = new Set(prev);
            next.add(targetFn);
            return next;
          });
        }

        // Opaque identities per function (from FUNCTIONS mock data)
        const podIdentities: Record<string, string[]> = {
          fibonacci1: [fixtureIdentity(1), fixtureIdentity(2)],
          fibonacci2: [fixtureIdentity(3)],
          kafka: [],
          mysql: [fixtureIdentity(5)],
          'ws-handler': ['aaa', 'bbb'],
        };

        setAct(prev => [...prev.slice(-50), {
          Id: `live-${counter}`,
          Type: type,
          Source: source,
          Target: target,
          QueueName: (type === 'enqueue' || type === 'dequeue') ? targetFn : null,
          TimestampMs: Date.now(),
          NodeId: counter % 2 === 0 ? 'slimfaas-0' : 'slimfaas-1',
          SourcePod: type === 'request_in' ? (podIdentities[fnNames[(counter + 1) % fnNames.length]]?.[0] ?? null) : null,
          TargetPod: (type === 'dequeue' || type === 'request_out' || type === 'event_publish')
            ? (podIdentities[targetFn]?.[counter % (podIdentities[targetFn]?.length || 1)] ?? null)
            : null,
        }]);

        // Update queue lengths dynamically
        setDynamicQueues(fnNames.map(n => ({ Name: n, Length: qLens[n] || 0 })));
      }, 800);
      return () => clearInterval(timer);
    }, []);
    return (
      <NetworkMap
        functions={FUNCTIONS}
        jobs={JOBS}
        queues={dynamicQueues}
        activity={act}
        queuesWithActivity={liveQueueFns}
        slimFaasReplicas={3}
        slimFaasNodes={[
          { Name: 'slimfaas-0', Status: 'Running' },
          { Name: 'slimfaas-1', Status: 'Running' },
          { Name: 'slimfaas-2', Status: 'Starting' },
        ]}
      />
    );
  },
};

export const DataTopology: Story = {
  name: 'Data stores and adjacent workload queues',
  render: () => {
    const [activity, setActivity] = React.useState<NetworkActivityEvent[]>([]);
    React.useEffect(() => {
      let sequence = 0;
      const timer = setInterval(() => {
        const job = sequence % 2 === 1;
        const kind = job ? 'files' : 'sets';
        const id = `data-story-${sequence++}`;
        const ingress: NetworkActivityEvent = { Id: id, Type: 'data_request', Source: job ? 'daily-report' : 'fibonacci1',
          SourcePod: job ? 'daily-report-slimfaas-job-a1' : 'fib1-pod-0', Target: 'slimfaas', TargetPod: null,
          QueueName: null, TimestampMs: Date.now(), NodeId: 'slimfaas-0', DataKind: kind, DataOperation: 'write', ReceivedAt: performance.now() };
        setActivity(previous => [...previous, ingress, { ...ingress, Id: `${id}-store`, Type: 'data_access', CorrelationId: id, DataStatusCode: 200 }].slice(-100));
      }, 2200);
      return () => clearInterval(timer);
    }, []);
    return <NetworkMap functions={FUNCTIONS} jobs={JOBS} queues={QUEUES} activity={activity}
      queuesWithActivity={FUNCTIONS_WITH_QUEUE_ACTIVITY} slimFaasReplicas={1}
      slimFaasNodes={[{ Name: 'slimfaas-0', Status: 'Running', Role: 'Leader' }]}
      dataSummary={{ Sets: 12, Files: 3, SetBytes: 4096, FileBytes: 1048576, UnknownFileSizes: 0 }}
      streams={[{ Name: 'orders', Visibility: 'Public', RetainedMessageCount: 4, VisibleFunctionCount: 2,
        MaxAgeSeconds: 86400, MaxLength: 100000, Revision: 1, Generation: 'demo', CapturedAt: '',
        OldestAppendedAt: null, NewestAppendedAt: null, EarliestMessageId: null, LatestMessageId: null }]} />;
  },
};

export const Pyramids: Story = {
  name: 'Mirrored pyramids with adjacent queues',
  args: makePyramidFixture(),
};

function PyramidTraffic({ count }: { count: number }) {
  const fixture = React.useMemo(() => makePyramidFixture(count), [count]);
  const [activity, setActivity] = React.useState<NetworkActivityEvent[]>([]);
  React.useEffect(() => {
    let wave = 0;
    const timer = setInterval(() => {
      const events = pyramidWave(fixture, wave++);
      setActivity(previous => [...previous, ...events].slice(-count));
    }, 350);
    return () => clearInterval(timer);
  }, [fixture, count]);
  return <NetworkMap {...fixture} activity={activity} />;
}

export const FiftyPerSide: Story = {
  name: 'Live pyramids · 50 jobs and 50 functions',
  parameters: { layout: 'fullscreen' },
  render: () => <PyramidTraffic count={50} />,
};

export const HundredPerSide: Story = {
  name: 'Live pyramids · 100 jobs and 100 functions',
  parameters: { layout: 'fullscreen' },
  render: () => <PyramidTraffic count={100} />,
};
