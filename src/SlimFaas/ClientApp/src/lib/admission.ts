/** Browser-safe subset of the gateway snapshot. Never derive admission from the sampled activity feed. */
export interface FunctionAdmission {
  Mode: 'Local' | 'Strict';
  Waiting: number;
  Remaining: number | null;
  Dispatches: number;
  WindowSeconds: number;
}

export const capacityStates = {
  Available: { label: 'Available', tone: 'success', icon: '✓', reason: 'Eligible for new requests.' },
  NearCapacity: { label: 'Near capacity', tone: 'warning', icon: '!', reason: 'At least 80% in use. Still eligible.' },
  Full: { label: 'Full', tone: 'danger', icon: '×', reason: 'All pod slots are in use.' },
  Paused: { label: 'Paused', tone: 'danger', icon: 'Ⅱ', reason: 'An admission rule is blocking new requests.' },
  Stale: { label: 'Stale sample', tone: 'muted', icon: '?', reason: 'Admission paused until a fresh sample arrives.' },
  Missing: { label: 'No sample', tone: 'muted', icon: '?', reason: 'Waiting for valid metrics.' },
  NotReady: { label: 'Not ready', tone: 'muted', icon: '–', reason: 'Waiting for readiness.' },
  Draining: { label: 'Draining', tone: 'muted', icon: '–', reason: 'This pod is leaving service.' },
  WaitingForBudget: { label: 'Budget pending', tone: 'muted', icon: '?', reason: 'Waiting for the shared admission budget.' },
  FunctionFull: { label: 'Function full', tone: 'danger', icon: '×', reason: 'The function has no remaining slots.' },
} as const;

export const scrapeReasons = {
  Idle: 'No active or waiting requests.',
  Executing: 'The function is handling requests.',
  Waiting: 'Waiting requests speed up scraping for every ready pod.',
  Metrics: 'The previous sample indicated pressure.',
  Busy: 'Local in-flight requests reached the reported capacity.',
};

export interface PodAdmission {
  State: keyof typeof capacityStates;
  InFlight: number | null;
  Reported: number | null;
  Configured: number;
  Limit: number | null;
  Usable: number;
  Dispatches: number;
  Scrape?: { Mode: 'Idle' | 'Active' | 'Pressure' | null; Reason: keyof typeof scrapeReasons | null; IntervalMs: number; AgeMs: number } | null;
  Rule?: { Index: number; Value: number; StopAt: number; ResumeAt: number } | null;
}

export interface NodeBatching {
  Mode: 'Global' | 'PartitionedByKey';
  PartitionCount: number;
  RequestsPerSecond: number;
  FastPathEnabled: boolean;
  FastPathActive: boolean;
  DelayMs: number;
  CoalesceMs: number;
  QueueItems: number;
  QueueBytes: number;
}

function read(raw: unknown, key: string) {
  if (!raw || typeof raw !== 'object') return undefined;
  const fields = raw as Record<string, unknown>;
  return fields[key] ?? fields[key[0].toLowerCase() + key.slice(1)];
}
const positive = (v: unknown): v is number => typeof v === 'number' && Number.isFinite(v) && v >= 0;
const count = (v: unknown): v is number => positive(v) && Number.isSafeInteger(v);
const optionalCount = (v: unknown) => count(v) ? v : null;
const known = <T extends object>(list: T, key: unknown): key is keyof T =>
  typeof key === 'string' && Object.prototype.hasOwnProperty.call(list, key);

export function functionAdmission(raw: unknown): FunctionAdmission | undefined {
  if (!raw) return;
  const Mode = read(raw, 'Mode'), Waiting = read(raw, 'Waiting'), Dispatches = read(raw, 'Dispatches');
  const WindowSeconds = read(raw, 'WindowSeconds');
  if ((Mode === 'Local' || Mode === 'Strict') && count(Waiting) && count(Dispatches) && count(WindowSeconds) && WindowSeconds > 0)
    return { Mode, Waiting, Dispatches, WindowSeconds, Remaining: optionalCount(read(raw, 'Remaining')) };
}

function scrapeInfo(raw: unknown): PodAdmission['Scrape'] {
  if (!raw) return;
  const Mode = read(raw, 'Mode'), Reason = read(raw, 'Reason');
  const IntervalMs = read(raw, 'IntervalMs'), AgeMs = read(raw, 'AgeMs');
  if (positive(IntervalMs) && positive(AgeMs)) return { IntervalMs, AgeMs,
    Mode: Mode === 'Idle' || Mode === 'Active' || Mode === 'Pressure' ? Mode : null,
    Reason: known(scrapeReasons, Reason) ? Reason : null };
}

function blockingRule(raw: unknown): PodAdmission['Rule'] {
  if (!raw) return;
  const Index = read(raw, 'Index'), Value = read(raw, 'Value'), StopAt = read(raw, 'StopAt'), ResumeAt = read(raw, 'ResumeAt');
  if (count(Index) && typeof Value === 'number' && typeof StopAt === 'number' && typeof ResumeAt === 'number' &&
      [Value, StopAt, ResumeAt].every(Number.isFinite)) return { Index, Value, StopAt, ResumeAt };
}

export function podAdmission(raw: unknown): PodAdmission | undefined {
  if (!raw) return;
  const State = read(raw, 'State'), Usable = read(raw, 'Usable'), Configured = read(raw, 'Configured'), Dispatches = read(raw, 'Dispatches');
  if (!known(capacityStates, State) || !count(Usable) || !count(Configured) || !count(Dispatches)) return;
  return { State, Usable, Configured, Dispatches, InFlight: optionalCount(read(raw, 'InFlight')),
    Limit: optionalCount(read(raw, 'Limit')), Reported: optionalCount(read(raw, 'Reported')),
    Scrape: scrapeInfo(read(raw, 'Scrape')), Rule: blockingRule(read(raw, 'Rule')) };
}

export function nodeBatching(raw: unknown): NodeBatching | undefined {
  if (!raw) return;
  const Mode = read(raw, 'Mode'), PartitionCount = read(raw, 'PartitionCount'), RequestsPerSecond = read(raw, 'RequestsPerSecond');
  const FastPathEnabled = read(raw, 'FastPathEnabled'), FastPathActive = read(raw, 'FastPathActive');
  const DelayMs = read(raw, 'DelayMs'), CoalesceMs = read(raw, 'CoalesceMs');
  const QueueItems = read(raw, 'QueueItems'), QueueBytes = read(raw, 'QueueBytes');
  if ((Mode === 'Global' || Mode === 'PartitionedByKey') && count(PartitionCount) && positive(RequestsPerSecond) &&
      typeof FastPathEnabled === 'boolean' && typeof FastPathActive === 'boolean' &&
      positive(DelayMs) && positive(CoalesceMs) && count(QueueItems) && count(QueueBytes))
    return { Mode, PartitionCount, RequestsPerSecond, FastPathEnabled, FastPathActive, DelayMs, CoalesceMs, QueueItems, QueueBytes };
}

export function occupancy(pod: PodAdmission) {
  return pod.Limit && pod.InFlight != null ? Math.min(1, pod.InFlight / pod.Limit) : 0;
}

const percentage = new Intl.NumberFormat(undefined, { style: 'percent', maximumFractionDigits: 1 });
export function dispatchShare(pod: PodAdmission, fn: FunctionAdmission) {
  return fn.Dispatches ? percentage.format(pod.Dispatches / fn.Dispatches) : '—';
}

export function capacityLabel(pod: PodAdmission) {
  return `${capacityStates[pod.State].label} · ${pod.InFlight ?? '?'}/${pod.Limit ?? '?'} in flight · ${pod.Usable} usable`;
}

export function remainingSlots(fn: FunctionAdmission) {
  return `${fn.Remaining ?? 'Unknown'} ${fn.Mode === 'Strict' ? 'shared' : 'local'} ${fn.Remaining === 1 ? 'slot' : 'slots'} left`;
}
