import { functionAdmission, nodeBatching, podAdmission } from '../lib/admission.ts';
import { scalingSummary } from '../lib/scalingSummary.ts';
import { appendActivity } from '../lib/live.ts';
import { useEffect, useRef, useState, useCallback } from 'react';
import type { PodRequests, ScaleDownTimeout, DataSummary, FunctionStatusDetailed, QueueInfo, NetworkActivityEvent, StatusStreamPayload, SlimFaasNodeInfo, JobConfigurationStatus } from '../types';
import { jobQueues } from '../lib/topology.ts';
import { isDeadLetterSummary, type DeadLetterSummary } from '../lib/deadLetters.ts';
import { isStreamSummary, isStreamFunction, type StreamSummary, type StreamFunction } from '../lib/streams.ts';

const COOLDOWN_MS = 3000;
const ACTIVITY_FLUSH_MS = 100;
const ACTIVITY_IMMEDIATE_FLUSH_SIZE = 200;

function pick<T = unknown>(obj: unknown, pascal: string, camel: string): T | undefined {
  if (!obj || typeof obj !== 'object') return undefined;
  const rec = obj as Record<string, unknown>;
  return (rec[pascal] ?? rec[camel]) as T | undefined;
}

function asString(value: unknown, fallback = ''): string {
  return typeof value === 'string' ? value : fallback;
}

function asNumber(value: unknown, fallback = 0): number {
  return typeof value === 'number' && Number.isFinite(value) ? value : fallback;
}

function asNullableNumber(value: unknown): number | null {
  if (typeof value === 'number' && Number.isFinite(value)) {
    return value;
  }
  if (typeof value === 'string') {
    const parsed = Number(value);
    return Number.isFinite(parsed) ? parsed : null;
  }
  return null;
}

function asArray<T = unknown>(value: unknown): T[] {
  return Array.isArray(value) ? value as T[] : [];
}

function normalizeScaleDownTimeout(raw: unknown): ScaleDownTimeout[] {
  return asArray(raw).map((item) => ({
    Time: asString(pick(item, 'Time', 'time')),
    Value: asNullableNumber(pick(item, 'Value', 'value')) ?? undefined,
    MinActiveReplicas: asNullableNumber(pick(item, 'MinActiveReplicas', 'minActiveReplicas')) ?? undefined,
    MinIdleReplicas: asNullableNumber(pick(item, 'MinIdleReplicas', 'minIdleReplicas')) ?? undefined,
  }));
}

function normalizeRequests(raw: unknown): PodRequests | undefined {
  const read = (key: string) => pick<number>(raw, key, key[0].toLowerCase() + key.slice(1));
  const cpu = read('CpuMillis'), memory = read('MemoryBytes'), known = read('KnownPods'), unknown = read('UnknownPods');
  if (cpu == null || memory == null || known == null || unknown == null ||
      ![cpu, memory, known, unknown].every(v => Number.isFinite(v) && v >= 0)) return undefined;
  return { CpuMillis: cpu, MemoryBytes: memory, KnownPods: known, UnknownPods: unknown };
}

function observation(raw: unknown) {
  const lifecycle = asString(pick(raw, 'Lifecycle', 'lifecycle'));
  const requests = normalizeRequests(pick(raw, 'Requests', 'requests'));
  return { ...(lifecycle && { Lifecycle: lifecycle }), ...(requests && { Requests: requests }) };
}

function normalizeFunctions(raw: unknown): FunctionStatusDetailed[] {
  return asArray(raw).map((entry) => {
    const pods = pick(entry, 'Pods', 'pods');
    const resources = pick<Record<string, unknown>>(entry, 'Resources', 'resources');
    const schedule = pick<Record<string, unknown>>(entry, 'Schedule', 'schedule');
    const scheduleDefault = (schedule?.Default ?? schedule?.default) as Record<string, unknown> | null | undefined;
    const scale = pick<Record<string, unknown>>(entry, 'Scale', 'scale');

    return {
      Name: asString(pick(entry, 'Name', 'name')),
      Admission: functionAdmission(pick(entry, 'Admission', 'admission')),
      Scaling: scalingSummary(pick(entry, 'Scaling', 'scaling')),
      NumberReady: asNumber(pick(entry, 'NumberReady', 'numberReady')),
      NumberRequested: asNumber(pick(entry, 'NumberRequested', 'numberRequested')),
      PodType: asString(pick(entry, 'PodType', 'podType')),
      Visibility: asString(pick(entry, 'Visibility', 'visibility')),
      Trust: asString(pick(entry, 'Trust', 'trust')),
      ReplicasMin: asNumber(pick(entry, 'ReplicasMin', 'replicasMin')),
      ReplicasAtStart: asNumber(pick(entry, 'ReplicasAtStart', 'replicasAtStart')),
      TimeoutSecondBeforeSetReplicasMin: asNumber(pick(entry, 'TimeoutSecondBeforeSetReplicasMin', 'timeoutSecondBeforeSetReplicasMin')),
      NumberParallelRequest: asNumber(pick(entry, 'NumberParallelRequest', 'numberParallelRequest')),
      NumberParallelRequestPerPod: asNumber(pick(entry, 'NumberParallelRequestPerPod', 'numberParallelRequestPerPod')),
      Resources: resources ? {
        CpuRequest: asString(resources.CpuRequest ?? resources.cpuRequest ?? null, '') || null,
        CpuLimit: asString(resources.CpuLimit ?? resources.cpuLimit ?? null, '') || null,
        MemoryRequest: asString(resources.MemoryRequest ?? resources.memoryRequest ?? null, '') || null,
        MemoryLimit: asString(resources.MemoryLimit ?? resources.memoryLimit ?? null, '') || null,
      } : null,
      Schedule: schedule ? {
        TimeZoneID: asString(schedule.TimeZoneID ?? schedule.timeZoneID),
        Default: scheduleDefault ? {
          WakeUp: asArray<string>(scheduleDefault.WakeUp ?? scheduleDefault.wakeUp),
          ScaleDownTimeout: normalizeScaleDownTimeout(scheduleDefault.ScaleDownTimeout ?? scheduleDefault.scaleDownTimeout),
        } : null,
      } : null,
      Scale: (scale ?? null) as FunctionStatusDetailed['Scale'],
      Retry: (() => {
        const retry = pick<Record<string, unknown>>(entry, 'Retry', 'retry');
        if (!retry) return null;
        const normalizeEntry = (raw: unknown) => {
          if (!raw || typeof raw !== 'object') return null;
          const r = raw as Record<string, unknown>;
          return {
            HttpTimeout: asNumber(r.HttpTimeout ?? r.httpTimeout),
            TimeoutRetries: asArray<number>(r.TimeoutRetries ?? r.timeoutRetries),
            HttpStatusRetries: asArray<number>(r.HttpStatusRetries ?? r.httpStatusRetries),
          };
        };
        return {
          DefaultAsync: normalizeEntry(retry.DefaultAsync ?? retry.defaultAsync),
          DefaultPublish: normalizeEntry(retry.DefaultPublish ?? retry.defaultPublish),
        };
      })(),
      SubscribeEvents: asArray(pick(entry, 'SubscribeEvents', 'subscribeEvents')).map((evt) => ({
        Name: asString(pick(evt, 'Name', 'name')),
        Visibility: pick(evt, 'Visibility', 'visibility') as string | number,
      })),
      PathsStartWithVisibility: asArray(pick(entry, 'PathsStartWithVisibility', 'pathsStartWithVisibility')).map((path) => ({
        Path: asString(pick(path, 'Path', 'path')),
        Visibility: asString(pick(path, 'Visibility', 'visibility')),
      })),
      DependsOn: asArray<string>(pick(entry, 'DependsOn', 'dependsOn')),
      Pods: Array.isArray(pods) ? pods.map((pod) => ({
        Name: asString(pick(pod, 'Name', 'name')),
        Status: asString(pick(pod, 'Status', 'status')),
        Ready: Boolean(pick(pod, 'Ready', 'ready')),
        ...observation(pod),
        Admission: podAdmission(pick(pod, 'Admission', 'admission')),
        Identity: asString(pick(pod, 'Identity', 'identity')),
      })) : null,
    };
  });
}

function normalizeJobs(raw: unknown): JobConfigurationStatus[] {
  return asArray(raw).map((entry) => ({
    Name: asString(pick(entry, 'Name', 'name')),
    Visibility: asString(pick(entry, 'Visibility', 'visibility')),
    Image: asString(pick(entry, 'Image', 'image')),
    ImagesWhitelist: asArray<string>(pick(entry, 'ImagesWhitelist', 'imagesWhitelist')),
    NumberParallelJob: asNumber(pick(entry, 'NumberParallelJob', 'numberParallelJob')),
    Resources: (pick(entry, 'Resources', 'resources') ?? null) as JobConfigurationStatus['Resources'],
    DependsOn: asArray<string>(pick(entry, 'DependsOn', 'dependsOn')),
    Schedules: asArray(pick(entry, 'Schedules', 'schedules')).map((s) => ({
      Id: asString(pick(s, 'Id', 'id')),
      Schedule: asString(pick(s, 'Schedule', 'schedule')),
      Image: asString(pick(s, 'Image', 'image')),
      NextExecutionTimestamp: asNullableNumber(pick(s, 'NextExecutionTimestamp', 'nextExecutionTimestamp')),
      Resources: (pick(s, 'Resources', 'resources') ?? null) as JobConfigurationStatus['Schedules'][number]['Resources'],
      DependsOn: asArray<string>(pick(s, 'DependsOn', 'dependsOn')),
    })),
    RunningJobs: asArray(pick(entry, 'RunningJobs', 'runningJobs')).map((rj) => ({
      Name: asString(pick(rj, 'Name', 'name')),
      Status: asString(pick(rj, 'Status', 'status')),
      ...observation(rj),
      ElementId: asString(pick(rj, 'ElementId', 'elementId')),
      InQueueTimestamp: asNumber(pick(rj, 'InQueueTimestamp', 'inQueueTimestamp')),
      StartTimestamp: asNumber(pick(rj, 'StartTimestamp', 'startTimestamp')),
    })),
    QueueLength: asNumber(pick(entry, 'QueueLength', 'queueLength')),
  }));
}

function normalizeQueues(raw: unknown): QueueInfo[] {
  return asArray(raw).map((entry) => ({
    Name: asString(pick(entry, 'Name', 'name')),
    Length: asNumber(pick(entry, 'Length', 'length')),
  }));
}

function normalizeActivity(raw: unknown): NetworkActivityEvent[] {
  return asArray(raw).map((entry) => ({
    Id: asString(pick(entry, 'Id', 'id')),
    Type: asString(pick(entry, 'Type', 'type')),
    Source: asString(pick(entry, 'Source', 'source')),
    Target: asString(pick(entry, 'Target', 'target')),
    QueueName: asString(pick(entry, 'QueueName', 'queueName'), '') || null,
    TimestampMs: asNumber(pick(entry, 'TimestampMs', 'timestampMs')),
    NodeId: asString(pick(entry, 'NodeId', 'nodeId')),
    SourcePod: asString(pick(entry, 'SourcePod', 'sourcePod'), '') || null,
    TargetPod: asString(pick(entry, 'TargetPod', 'targetPod'), '') || null,
    CorrelationId: asString(pick(entry, 'CorrelationId', 'correlationId'), '') || null,
    DeadLetterId: asString(pick(entry, 'DeadLetterId', 'deadLetterId'), '') || null,
    ElementId: asString(pick(entry, 'ElementId', 'elementId'), '') || null,
    OriginalElementId: asString(pick(entry, 'OriginalElementId', 'originalElementId'), '') || null,
    DataKind: asString(pick(entry, 'DataKind', 'dataKind'), '') || null,
    DataOperation: asString(pick(entry, 'DataOperation', 'dataOperation'), '') || null,
    DataStatusCode: asNullableNumber(pick(entry, 'DataStatusCode', 'dataStatusCode')),
    StreamName: asString(pick(entry, 'StreamName', 'streamName'), '') || null,
    StreamFunction: asString(pick(entry, 'StreamFunction', 'streamFunction'), '') || null,
    StreamMessageId: asString(pick(entry, 'StreamMessageId', 'streamMessageId'), '') || null,
  }));
}

export function normalizeSlimFaasNodes(raw: unknown): SlimFaasNodeInfo[] {
  return asArray(raw).map((entry) => {
    const role = pick(entry, 'Role', 'role');
    const local = pick(entry, 'IsLocal', 'isLocal');
    return {
      Name: asString(pick(entry, 'Name', 'name')),
      Status: asString(pick(entry, 'Status', 'status')),
      ...observation(entry),
      ...(typeof local === 'boolean' && { IsLocal: local }),
      ...(local === true && { Batching: nodeBatching(pick(entry, 'Batching', 'batching')) }),
      Role: role === 'Leader' || role === 'Follower' ? role : 'Unknown',
    };
  });
}

function normalizeDataSummary(raw: unknown): DataSummary | null {
  if (!raw || typeof raw !== 'object') return null;
  const result = Object.fromEntries(['Sets', 'Files', 'SetBytes', 'FileBytes', 'UnknownFileSizes'].map(key =>
    [key, pick(raw, key, key[0].toLowerCase() + key.slice(1))]));
  return Object.values(result).every(value => typeof value === 'number' && Number.isFinite(value) && value >= 0)
    ? result as unknown as DataSummary : null;
}

export function normalizePayload(raw: unknown): StatusStreamPayload {
  return {
    Requests: normalizeRequests(pick(raw, 'Requests', 'requests')),
    DataSummary: normalizeDataSummary(pick(raw, 'DataSummary', 'dataSummary')),
    Functions: normalizeFunctions(pick(raw, 'Functions', 'functions')),
    Queues: normalizeQueues(pick(raw, 'Queues', 'queues')),
    Jobs: normalizeJobs(pick(raw, 'Jobs', 'jobs')),
    RecentActivity: normalizeActivity(pick(raw, 'RecentActivity', 'recentActivity')),
    SlimFaasReplicas: asNumber(pick(raw, 'SlimFaasReplicas', 'slimFaasReplicas'), 1),
    SlimFaasNodes: normalizeSlimFaasNodes(pick(raw, 'SlimFaasNodes', 'slimFaasNodes')),
    LiveActivitySamplingRatio: asNumber(pick(raw, 'LiveActivitySamplingRatio', 'liveActivitySamplingRatio'), 1),
    MaxLiveEventsPerSecond: asNumber(pick(raw, 'MaxLiveEventsPerSecond', 'maxLiveEventsPerSecond')),
    FrontEnabled: pick(raw, 'FrontEnabled', 'frontEnabled') as boolean | undefined,
    FrontMessage: pick(raw, 'FrontMessage', 'frontMessage') as string | null | undefined,
    DeadLetters: asArray(pick(raw, 'DeadLetters', 'deadLetters')).filter(isDeadLetterSummary),
    DeadLettersFrontEnabled: pick(raw, 'DeadLettersFrontEnabled', 'deadLettersFrontEnabled') === true,
    DeadLettersAccessible: pick(raw, 'DeadLettersAccessible', 'deadLettersAccessible') === true,
    Streams: asArray(pick(raw, 'Streams', 'streams')).filter(isStreamSummary),
    StreamSubscriptions: asArray(pick(raw, 'StreamSubscriptions', 'streamSubscriptions')).filter(isStreamFunction),
    StreamsAvailable: pick(raw, 'StreamsAvailable', 'streamsAvailable') === true,
    StreamsFrontEnabled: (pick(raw, 'StreamsFrontEnabled', 'streamsFrontEnabled') ?? pick(raw, 'StreamsAvailable', 'streamsAvailable')) === true,
    StreamsAccessible: (pick(raw, 'StreamsAccessible', 'streamsAccessible') ?? pick(raw, 'StreamsAvailable', 'streamsAvailable')) === true,
    StreamsTruncated: pick(raw, 'StreamsTruncated', 'streamsTruncated') === true,
  };
}

export function useStatusStream(includeActivity = true) {
  const [activitySession, setActivitySession] = useState(0);
  const [functions, setFunctions] = useState<FunctionStatusDetailed[]>([]);
  const [queues, setQueues] = useState<QueueInfo[]>([]);
  const [jobs, setJobs] = useState<JobConfigurationStatus[]>([]);
  const [activity, setActivity] = useState<NetworkActivityEvent[]>([]);
  const [loading, setLoading] = useState(true);
  const [actionError, setActionError] = useState<string | null>(null);
  const [samplingRatio, setSamplingRatio] = useState(1);
  const [maxLiveEventsPerSecond, setMaxLiveEventsPerSecond] = useState(0);
  const [error, setError] = useState<string | null>(null);
  const [coolingDown, setCoolingDown] = useState<Set<string>>(new Set());
  const [wakeAllCooling, setWakeAllCooling] = useState(false);
  const pendingWake = useRef(new Set<string | null>());
  const [queuesWithActivity, setQueuesWithActivity] = useState<Set<string>>(new Set());
  const [slimFaasReplicas, setSlimFaasReplicas] = useState(1);
  const [slimFaasNodes, setSlimFaasNodes] = useState<SlimFaasNodeInfo[]>([]);
  const [frontEnabled, setFrontEnabled] = useState(true);
  const [frontMessage, setFrontMessage] = useState<string | null>(null);
  const [deadLetters, setDeadLetters] = useState<DeadLetterSummary[]>([]);
  const [deadLettersFrontEnabled, setDeadLettersFrontEnabled] = useState(false);
  const [deadLettersAccessible, setDeadLettersAccessible] = useState(false);
  const [streams, setStreams] = useState<StreamSummary[]>([]);
  const [streamSubscriptions, setStreamSubscriptions] = useState<StreamFunction[]>([]);
  const [streamsAvailable, setStreamsAvailable] = useState(false);
  const [streamsFrontEnabled, setStreamsFrontEnabled] = useState(false);
  const [streamsAccessible, setStreamsAccessible] = useState(false);
  const [requests, setRequests] = useState<PodRequests>();
  const [dataSummary, setDataSummary] = useState<DataSummary | null>(null);
  const [streamsTruncated, setStreamsTruncated] = useState(false);

  const eventSourceRef = useRef<EventSource | null>(null);
  const reconnectFailures = useRef(0);
  const reconnectTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const dataAvailableRef = useRef(false);
  const activityBufferRef = useRef<NetworkActivityEvent[]>([]);
  const activityFlushTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);

  const flushActivityBuffer = useCallback(() => {
    if (activityFlushTimerRef.current) {
      clearTimeout(activityFlushTimerRef.current);
      activityFlushTimerRef.current = null;
    }

    const batch = activityBufferRef.current;
    if (batch.length === 0) return;
    activityBufferRef.current = [];

    setActivity(prev => {
      return appendActivity(prev, batch);
    });

    const usedQueues = new Set<string>();
    for (const evt of batch) {
      if (evt.Type === 'enqueue' || evt.Type === 'dequeue') {
        usedQueues.add(evt.QueueName ?? evt.Target);
      }
    }

    if (usedQueues.size > 0) {
      setQueuesWithActivity(prev => {
        let changed = false;
        const next = new Set(prev);
        usedQueues.forEach(name => {
          if (!next.has(name)) {
            next.add(name);
            changed = true;
          }
        });
        return changed ? next : prev;
      });
    }
  }, []);

  const enqueueActivityBatch = useCallback((events: NetworkActivityEvent[]) => {
    if (events.length === 0) return;
    const receivedAt = performance.now();
    for (const event of events) if (!event.DataKind || dataAvailableRef.current)
      activityBufferRef.current.push({ ...event, ReceivedAt: receivedAt });
    if (activityBufferRef.current.length === 0) return;

    if (activityBufferRef.current.length >= ACTIVITY_IMMEDIATE_FLUSH_SIZE) {
      flushActivityBuffer();
      return;
    }

    if (!activityFlushTimerRef.current) {
      activityFlushTimerRef.current = setTimeout(flushActivityBuffer, ACTIVITY_FLUSH_MS);
    }
  }, [flushActivityBuffer]);

  const connect = useCallback(() => {
    if (eventSourceRef.current) {
      eventSourceRef.current.close();
    }
    if (activityFlushTimerRef.current) {
      clearTimeout(activityFlushTimerRef.current);
      activityFlushTimerRef.current = null;
    }
    activityBufferRef.current = [];
    dataAvailableRef.current = false;

    const es = new EventSource(`/status-functions-stream${includeActivity ? '' : '?activity=false'}`);
    eventSourceRef.current = es;
    // Start each SSE session with live-only activity (no historical replay).
    setActivity([]);
    setActivitySession(session => session + 1);

    es.addEventListener('state', (e: MessageEvent) => {
      if (eventSourceRef.current !== es) return;
      try {
        const payload = normalizePayload(JSON.parse(e.data));
        setFunctions(payload.Functions ?? []);
        setQueues(payload.Queues ?? []);
        setJobs(payload.Jobs ?? []);
        // Keep activity feed live-only from `activity` SSE events.
        // Do not hydrate from state snapshots to avoid replaying history.
        setSlimFaasReplicas(payload.SlimFaasReplicas ?? 1);
        setSlimFaasNodes(payload.SlimFaasNodes ?? []);
        setFrontEnabled(payload.FrontEnabled ?? true);
        setSamplingRatio(payload.LiveActivitySamplingRatio ?? 1);
        setMaxLiveEventsPerSecond(payload.MaxLiveEventsPerSecond ?? 0);
        setFrontMessage(payload.FrontMessage ?? null);
        setDeadLetters(payload.DeadLetters ?? []);
        setDeadLettersFrontEnabled(payload.DeadLettersFrontEnabled === true);
        setDeadLettersAccessible(payload.DeadLettersAccessible === true);
        const streamsVisible = payload.StreamsFrontEnabled === true && payload.StreamsAccessible === true;
        setStreams(streamsVisible ? payload.Streams ?? [] : []);
        setStreamSubscriptions(streamsVisible ? payload.StreamSubscriptions ?? [] : []);
        setStreamsAvailable(streamsVisible);
        setStreamsFrontEnabled(payload.StreamsFrontEnabled === true);
        setStreamsAccessible(payload.StreamsAccessible === true);
        setStreamsTruncated(payload.StreamsTruncated === true);
        setRequests(payload.Requests ?? undefined);
        setDataSummary(payload.DataSummary ?? null);
        dataAvailableRef.current = !!payload.DataSummary;
        if (!dataAvailableRef.current) {
          activityBufferRef.current = activityBufferRef.current.filter(event => !event.DataKind);
          setActivity(previous => previous.filter(event => !event.DataKind));
        }
        setError(null);
        reconnectFailures.current = 0;
        setLoading(false);

        // Detect queue usage from current queue lengths only (live view).
        const queues = [...(payload.Queues ?? []), ...jobQueues(payload.Jobs)];
        const usedQueues = new Set<string>();
        for (const q of queues) {
          if (q.Length > 0) {
            usedQueues.add(q.Name);
          }
        }
        const knownQueues = new Set([...payload.Functions.map(fn => fn.Name), ...queues.map(q => q.Name)]);
        setQueuesWithActivity(prev => {
          const next = new Set([...prev].filter(name => knownQueues.has(name)));
          usedQueues.forEach(name => next.add(name));
          return next.size === prev.size && [...next].every(name => prev.has(name)) ? prev : next;
        });
      } catch (err) {
        console.warn('Unable to parse status stream state event.', err);
      }
    });

    es.addEventListener('activity', (e: MessageEvent) => {
      if (eventSourceRef.current !== es) return;
      try {
        const evt = normalizeActivity([JSON.parse(e.data)])[0];
        if (!evt) return;
        enqueueActivityBatch([evt]);
      } catch (err) {
        console.warn('Unable to parse status stream activity event.', err);
      }
    });

    es.addEventListener('activity_batch', (e: MessageEvent) => {
      if (eventSourceRef.current !== es) return;
      try {
        enqueueActivityBatch(normalizeActivity(JSON.parse(e.data)));
      } catch (err) {
        console.warn('Unable to parse status stream activity_batch event.', err);
      }
    });

    es.onerror = () => {
      if (eventSourceRef.current !== es) return;
      reconnectFailures.current++;
      setError(reconnectFailures.current < 6 ? 'Stream disconnected, reconnecting…' : 'Stream disconnected. Reload this page to reconnect.');
      es.close();
      eventSourceRef.current = null;
      // Reconnect after a short delay
      if (reconnectFailures.current < 6) reconnectTimer.current = setTimeout(() => connect(), Math.min(30000, 1000 * 2 ** reconnectFailures.current));
    };
  }, [enqueueActivityBatch, includeActivity]);

  useEffect(() => {
    connect();
    return () => {
      if (eventSourceRef.current) eventSourceRef.current.close();
      if (reconnectTimer.current) clearTimeout(reconnectTimer.current);
      if (activityFlushTimerRef.current) clearTimeout(activityFlushTimerRef.current);
    };
  }, [connect]);

  const wakeUp = useCallback(async (name: string | null) => {
    if (pendingWake.current.has(name)) return;
    pendingWake.current.add(name);
    const started = performance.now();
    if (name === null) setWakeAllCooling(true);
    else setCoolingDown(current => new Set(current).add(name));
    setActionError(null);
    try {
      const url = name === null ? '/wake-functions' : `/wake-function/${encodeURIComponent(name)}`;
      const response = await fetch(url, { method: 'POST' });
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
    } catch (err) {
      setActionError(`Unable to wake ${name ?? 'functions'}: ${err instanceof Error ? err.message : String(err)}`);
    } finally {
      setTimeout(() => {
        pendingWake.current.delete(name);
        if (name === null) setWakeAllCooling(false);
        else setCoolingDown(current => {
          const next = new Set(current);
          next.delete(name);
          return next;
        });
      }, Math.max(0, COOLDOWN_MS - (performance.now() - started)));
    }
  }, []);

  const wakeUpAll = useCallback(() => wakeUp(null), [wakeUp]);

  return {
    functions, requests, dataSummary,
    queues,
    jobs,
    activity, activitySession,
    loading,
    error,
    wakeUp,
    wakeUpAll,
    coolingDown,
    wakeAllCooling,
    queuesWithActivity,
    slimFaasReplicas,
    slimFaasNodes,
    frontEnabled,
    deadLetters, deadLettersFrontEnabled, deadLettersAccessible,
    streams, streamSubscriptions, streamsAvailable, streamsFrontEnabled, streamsAccessible, streamsTruncated,
    frontMessage, actionError, samplingRatio, maxLiveEventsPerSecond,
  };
}
