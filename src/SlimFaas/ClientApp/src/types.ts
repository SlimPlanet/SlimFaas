import type { FunctionAdmission, NodeBatching, PodAdmission } from './lib/admission.ts';
import type { ScalingSummary } from './lib/scalingSummary.ts';

export interface PodRequests { CpuMillis: number; MemoryBytes: number; KnownPods: number; UnknownPods: number }
interface PodObservation { Lifecycle?: string | null; Requests?: PodRequests | null }

export interface PodStatus extends PodObservation {
  Admission?: PodAdmission;
  Name: string;
  Status: string;
  Ready: boolean;
  Identity: string; // Opaque server identity used to correlate activity with this replica.
}

export interface ResourcesConfiguration {
  CpuRequest: string | null;
  CpuLimit: string | null;
  MemoryRequest: string | null;
  MemoryLimit: string | null;
}

export interface ScaleDownTimeout {
  Time: string;
  Value?: number;
  MinActiveReplicas?: number;
  MinIdleReplicas?: number;
}

export interface DefaultSchedule {
  WakeUp: string[];
  ScaleDownTimeout: ScaleDownTimeout[];
}

export interface ScheduleConfig {
  TimeZoneID: string;
  Default: DefaultSchedule | null;
}

export interface SubscribeEvent {
  Name: string;
  Visibility: string | number;
}

export interface PathVisibility {
  Path: string;
  Visibility: string;
}

export interface ScaleTrigger {
  Source?: string | null;
  MetricType: string;
  MetricName: string;
  Query: string;
  Threshold: number;
}

export interface ScalePolicy {
  Type: string;
  Value: number;
  PeriodSeconds: number;
}

export interface ScaleDirectionBehavior {
  StabilizationWindowSeconds: number;
  Policies: ScalePolicy[];
}

export interface ScaleBehavior {
  ScaleUp: ScaleDirectionBehavior;
  ScaleDown: ScaleDirectionBehavior;
}

export interface ScaleConfig {
  Sources?: { Name: string; Url: string }[];
  ScaleFromZero?: boolean;
  ScrapeIntervalMilliseconds?: number | null;
  ReplicaMax: number | null;
  Triggers: ScaleTrigger[];
  Behavior: ScaleBehavior;
}

export interface RetryConfigEntry {
  HttpTimeout: number;
  TimeoutRetries: number[];
  HttpStatusRetries: number[];
}

export interface RetryConfig {
  DefaultAsync: RetryConfigEntry | null;
  DefaultPublish: RetryConfigEntry | null;
}

export interface FunctionStatusDetailed {
  Admission?: FunctionAdmission;
  Scaling?: ScalingSummary;
  Name: string;
  NumberReady: number;
  NumberRequested: number;
  PodType: string;
  Visibility: string;
  Trust: string;
  ReplicasMin: number;
  ReplicasAtStart: number;
  TimeoutSecondBeforeSetReplicasMin: number;
  NumberParallelRequest: number;
  NumberParallelRequestPerPod: number;
  Resources: ResourcesConfiguration | null;
  Schedule: ScheduleConfig | null;
  Scale: ScaleConfig | null;
  Retry: RetryConfig | null;
  SubscribeEvents: SubscribeEvent[] | null;
  PathsStartWithVisibility: PathVisibility[] | null;
  DependsOn: string[] | null;
  Pods: PodStatus[] | null;
}

// ---- Jobs ----

// ---- Network Activity / Stream ----

export interface NetworkActivityEvent {
  DeadLetterId?: string | null;
  ElementId?: string | null;
  OriginalElementId?: string | null;
  ReceivedAt?: number; // Browser-only monotonic receipt time; never read from server JSON.
  Id: string;
  Type: string; // "request_in", "enqueue", "dequeue", "request_out", "response", "event_publish", "request_waiting", "request_started", "request_end"
  Source: string;
  Target: string;
  QueueName: string | null;
  TimestampMs: number;
  NodeId: string;
  SourcePod: string | null;  // pod name, opaque address token or full SlimFaas job run name
  TargetPod: string | null;  // pod name or opaque address token of the downstream replica
  CorrelationId?: string | null; // Preceding activity id; completions reference their corresponding start.
  DataKind?: string | null;
  DataOperation?: string | null;
  DataStatusCode?: number | null;
  StreamName?: string | null;
  StreamFunction?: string | null;
  StreamMessageId?: string | null;
}

export interface QueueInfo {
  Name: string;
  Length: number;
}

export interface SlimFaasNodeInfo extends PodObservation {
  IsLocal?: boolean;
  Batching?: NodeBatching;
  Role?: 'Leader' | 'Follower' | 'Unknown' | null;
  Name: string;
  Status: string;  // "Running", "Starting", "Pending"
}

export interface DataSummary {
  Sets: number; Files: number; SetBytes: number; FileBytes: number; UnknownFileSizes: number;
}

export interface StatusStreamPayload {
  Requests?: PodRequests | null;
  DataSummary?: DataSummary | null;
  Streams?: import('./lib/streams').StreamSummary[];
  StreamSubscriptions?: import('./lib/streams').StreamFunction[];
  StreamsAvailable?: boolean;
  StreamsFrontEnabled?: boolean;
  StreamsAccessible?: boolean;
  StreamsTruncated?: boolean;
  DeadLetters?: import('./lib/deadLetters').DeadLetterSummary[];
  DeadLettersFrontEnabled?: boolean;
  DeadLettersAccessible?: boolean;
  Functions: FunctionStatusDetailed[];
  Queues: QueueInfo[];
  Jobs: JobConfigurationStatus[];
  RecentActivity: NetworkActivityEvent[];
  SlimFaasReplicas: number;
  SlimFaasNodes: SlimFaasNodeInfo[] | null;
  LiveActivitySamplingRatio?: number;
  MaxLiveEventsPerSecond?: number;
  FrontEnabled?: boolean;
  FrontMessage?: string | null;
}

// ---- Jobs ----

export interface CreateJobResources {
  Requests: Record<string, string> | null;
  Limits: Record<string, string> | null;
}

export interface RunningJobStatus extends PodObservation {
  Name: string;
  Status: string;
  ElementId: string;
  InQueueTimestamp: number;
  StartTimestamp: number;
}

export interface ScheduledJobInfo {
  Id: string;
  Schedule: string;
  Image: string;
  NextExecutionTimestamp: number | null;
  Resources: CreateJobResources | null;
  DependsOn: string[] | null;
}

export interface JobConfigurationStatus {
  Name: string;
  Visibility: string;
  Image: string;
  ImagesWhitelist: string[];
  NumberParallelJob: number;
  Resources: CreateJobResources | null;
  DependsOn: string[] | null;
  Schedules: ScheduledJobInfo[];
  RunningJobs: RunningJobStatus[];
  QueueLength: number; // Queued executions not yet created.
}
