import { capacityStates, dispatchShare, occupancy, remainingSlots, scrapeReasons, type FunctionAdmission, type NodeBatching, type PodAdmission } from '../lib/admission';
import { formatBytes } from '../lib/live';

export function CapacityBar({ pod }: { pod: PodAdmission }) {
  const state = capacityStates[pod.State];
  return <div className={`capacity capacity--${state.tone}`}>
    <div className="capacity__label"><strong>{state.label}</strong><span>{pod.InFlight ?? '?'} / {pod.Limit ?? '?'}</span></div>
    <div className="capacity__track" aria-hidden="true"><div className="capacity__fill" style={{ width: occupancy(pod) * 100 + '%' }} /></div>
  </div>;
}

export function DispatchCount({ pod, fn }: { pod: PodAdmission; fn: FunctionAdmission }) {
  return <div className="dispatch-count">
    <strong>{pod.Dispatches.toLocaleString()}</strong><span>{dispatchShare(pod, fn)}</span>
  </div>;
}

export function AdmissionSummary({ fn }: { fn: FunctionAdmission }) {
  return <div className="admission-summary">
    <div className="admission-summary__line">
      <strong>HTTP admission · {fn.Mode}</strong>
      <span>{fn.Waiting} waiting here</span>
      <span>{remainingSlots(fn)}</span>
    </div>
    <p className="admission-summary__scope">{fn.Mode === 'Strict' ? 'Shared reservations' : 'Local requests'} in flight.
      {' '}{fn.Dispatches.toLocaleString()} sync dispatches to listed pods on this gateway · last {fn.WindowSeconds} s · unsampled</p>
  </div>;
}

export function PodAdmissionDetails({ pod, fn }: { pod: PodAdmission; fn: FunctionAdmission }) {
  const rule = pod.Rule, scrape = pod.Scrape;
  return <section className="admission" aria-label="HTTP admission">
    <AdmissionSummary fn={fn} />
    <div className="admission__body">
      <CapacityBar pod={pod} />
      <p className="admission__reason">{capacityStates[pod.State].reason}
        {rule && <> Rule {rule.Index} observed <strong>{rule.Value}</strong> · StopAt ≥ {rule.StopAt} · ResumeAt ≤ {rule.ResumeAt}.</>}</p>
      <dl className="admission__values">
        <div><dt>In flight</dt><dd>{pod.InFlight ?? 'Unknown'}</dd></div>
        <div><dt>Reported capacity</dt><dd>{pod.Reported ?? 'Unknown'}</dd></div>
        <div><dt>Configured cap</dt><dd>{pod.Configured}</dd></div>
        <div><dt>Effective limit</dt><dd>{pod.Limit ?? 'Unknown'}</dd></div>
        <div><dt>Usable slots</dt><dd>{pod.Usable}</dd></div>
        <div><dt>Dispatches · {fn.WindowSeconds} s</dt><dd><DispatchCount pod={pod} fn={fn} /></dd></div>
      </dl>
      {scrape && <>
        <h3 className="admission__heading">Adaptive scraping · {scrape.Mode ?? 'Unknown'}</h3>
        <p className="admission__reason">Every {scrape.IntervalMs} ms · sample age {scrape.AgeMs.toLocaleString()} ms at snapshot.
          {' '}{scrape.Reason && scrapeReasons[scrape.Reason]}</p>
      </>}
    </div>
  </section>;
}

export function BatchingDetails({ batch, local }: { batch?: NodeBatching; local: boolean }) {
  return <section className="admission" aria-label="SlimData batching">
    <div className="admission__body">
      <h3 className="admission__heading">SlimData · Adaptive batching</h3>
      {batch && local ? <>
        <p className="admission__reason">Local mutations on this node · 5 s rate window · {batch.PartitionCount} {batch.PartitionCount === 1 ? 'queue' : 'queues'}</p>
        <dl className="admission__values">
          <div><dt>Mode</dt><dd>{batch.Mode}</dd></div>
          <div><dt>Mutations / s</dt><dd>{batch.RequestsPerSecond.toLocaleString()}</dd></div>
          <div><dt>Fast path</dt><dd>{!batch.FastPathEnabled ? 'Disabled' : batch.FastPathActive ? 'Active' : 'Standby'}</dd></div>
          <div><dt>Delay</dt><dd>{batch.DelayMs} ms</dd></div>
          <div><dt>Coalescing window</dt><dd>{batch.CoalesceMs} ms</dd></div>
          <div><dt>Queue depth</dt><dd>{batch.QueueItems.toLocaleString()} · {formatBytes(batch.QueueBytes)}</dd></div>
        </dl>
        <p className="admission__reason">For HTTP capacity, select a function replica.</p>
      </> : <p className="admission__reason">{local ? 'No recent sample.' : 'Only the node serving this dashboard reports its local queues.'}</p>}
    </div>
  </section>;
}
