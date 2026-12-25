import { count, known, optionalCount, read } from './observationFields.ts';

const actions = {
  ScaleUp: '↑ Scale up', ScaleDown: '↓ Scale down', Hold: 'Hold', Stable: 'Stable',
  Pending: 'Scale pending', Failed: 'Scale failed',
};
const reasons = {
  HttpDemand: 'HTTP demand', ActiveHttp: 'HTTP requests in flight',
  Stabilization: 'Stabilization window', PolicyLimited: 'Scaling policy limit',
  Minimum: 'Minimum replicas', Maximum: 'Maximum replicas',
  MissingGateway: 'Incomplete gateway data', InvalidSignal: 'Invalid scaling signal',
  DependenciesNotReady: 'Dependencies not ready', InfrastructureBlocked: 'Infrastructure blocked',
  InactivityPending: 'Waiting for idle timeout', InactivityElapsed: 'Idle timeout elapsed',
  ActivityWake: 'Activity detected', StreamDemand: 'Stream demand', ExternalWake: 'External wake-up',
  Metrics: 'Scaling metrics', Stable: 'Target unchanged',
};

export interface ScalingSummary {
  Action: keyof typeof actions;
  Current: number;
  Target: number;
  Reason: keyof typeof reasons;
  HttpDemand?: number | null;
  PerPod?: number | null;
  WindowSeconds?: number | null;
  Minimum?: number | null;
}

/** Use the controller's decision, never infer one from readiness or sampled traffic. */
export function scalingSummary(raw: unknown): ScalingSummary | undefined {
  if (!raw) return;
  const Action = read(raw, 'Action'), Reason = read(raw, 'Reason');
  const Current = read(raw, 'Current'), Target = read(raw, 'Target');
  if (!known(actions, Action) || !known(reasons, Reason) || !count(Current) || !count(Target)) return;
  if ((Action === 'ScaleUp' && Target <= Current) || (Action === 'ScaleDown' && Target >= Current) ||
      ((Action === 'Stable' || Action === 'Hold') && Target !== Current)) return;
  return { Action, Current, Target, Reason, HttpDemand: optionalCount(read(raw, 'HttpDemand')),
    PerPod: optionalCount(read(raw, 'PerPod')) || null, WindowSeconds: optionalCount(read(raw, 'WindowSeconds')),
    Minimum: optionalCount(read(raw, 'Minimum')) };
}

const pods = (n: number) => `${n} ${n === 1 ? 'pod' : 'pods'}`;

export function scalingLabel(s: ScalingSummary) {
  const { Action, Current, Target, Reason, HttpDemand, PerPod, WindowSeconds, Minimum } = s;
  const change = Current === Target ? pods(Current) : `${Current} → ${Target}`;
  const heading = `${actions[Action]} · ${change}`;
  const demand = HttpDemand == null ? '' : `${HttpDemand} ${HttpDemand === 1 ? 'request' : 'requests'}`;
  let detail = reasons[Reason];
  if (Reason === 'HttpDemand' && demand) {
    detail = PerPod ? `${demand} · ${PerPod} per pod` : demand;
  } else if (Reason === 'Stabilization' && WindowSeconds) {
    detail = `${WindowSeconds} s stabilization window`;
  } else if (Reason === 'PolicyLimited' && WindowSeconds) {
    detail = `Scaling policy · ${WindowSeconds} s period`;
  } else if (Reason === 'Minimum' && Minimum != null) {
    detail = Current === Minimum && Target === Minimum ? 'Minimum reached' : `Minimum ${pods(Minimum)}`;
  }
  if (Action === 'ScaleDown' && demand && (Reason === 'Minimum' || Reason === 'Stabilization')) {
    detail = `${demand} · ${detail}`;
  }
  return { action: Action, heading, detail };
}
