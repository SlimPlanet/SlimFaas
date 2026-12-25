import { useState } from 'react';
import type { FunctionStatusDetailed, JobConfigurationStatus } from '../types.ts';
import { capacityStates } from '../lib/admission';
import { AdmissionSummary, CapacityBar, DispatchCount } from './AdmissionDetails';
import { actorLink } from '../lib/dashboard';
import { nodeId } from '../lib/topology';
import { requestLabel } from '../lib/podObservation';
import { paginate } from '../lib/live.ts';
import Pagination from './Pagination';
import DetailPanel from './DetailPanel';
import { deadLetterLink, type DeadLetterSummary } from '../lib/deadLetters';

interface Props { workload: FunctionStatusDetailed | JobConfigurationStatus; deadLetters?: DeadLetterSummary }

export default function WorkloadDetails({ workload, onClose, deadLetters }: Props & { onClose: () => void }) {
  return <DetailPanel title={workload.Name} eyebrow={'Pods' in workload ? 'Function' : 'Job configuration'} onClose={onClose}>
    <WorkloadInfo workload={workload} deadLetters={deadLetters} showScalingLink />
  </DetailPanel>;
}

export function WorkloadInfo({ workload, deadLetters, showScalingLink = false }: Props & { showScalingLink?: boolean }) {
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(0);
  const isFunction = 'Pods' in workload;
  const admission = isFunction && workload.Admission;
  const instances = isFunction ? workload.Pods ?? [] : workload.RunningJobs;
  const query = search.toLowerCase();
  const filtered = instances.filter(instance => {
    const state = 'Admission' in instance && instance.Admission ? capacityStates[instance.Admission.State].label : '';
    const id = 'ElementId' in instance ? instance.ElementId : instance.Identity;
    return `${instance.Name} ${id} ${instance.Status} ${instance.Lifecycle ?? ''} ${state}`.toLowerCase().includes(query);
  });
  const paged = paginate(filtered, page);
  return <>
      {showScalingLink && isFunction && <a className="overview-actions__link" href={`#/live/scaling?function=${encodeURIComponent(workload.Name)}`}>Inspect scaling and open playground →</a>}
      {deadLetters && <p className="notice">DLQ: {deadLetters.Count} retained. <a href={deadLetterLink(deadLetters.Function)}>Open dead letters</a></p>}
      <h3 className="detail-panel__heading">{isFunction ? 'Replicas' : 'Executions'}</h3>
      <label className="field">Find an instance<input className="field__input" type="search" placeholder="Name, identity or status…" value={search} onChange={e => { setSearch(e.target.value); setPage(0); }} /></label>
      {admission ? <>
        <AdmissionSummary fn={admission} />
        <div className="table-wrap replica-table"><table className="table">
          <thead className="table__head"><tr>
            <th className="table__th">Pod · status</th><th className="table__th">HTTP · in flight / limit</th>
            <th className="table__th">Usable</th><th className="table__th">Sent · share</th><th className="table__th">CPU / RAM requests</th>
          </tr></thead>
          <tbody>{paged.items.map(instance => 'Identity' in instance && <tr key={instance.Name} className="table__row">
            <td className="table__td">
              <a className="table__link" href={actorLink(nodeId('pod', workload.Name + '/' + instance.Name))}>{instance.Name}</a>
              <span className="replica-table__meta">{instance.Lifecycle ?? instance.Status}</span>
              <details><summary className="replica-table__summary">Identifier</summary><code className="replica-table__identity">{instance.Identity}</code></details>
            </td>
            <td className="table__td">{instance.Admission ? <CapacityBar pod={instance.Admission} /> : 'Unknown'}</td>
            <td className="table__td">{instance.Admission?.Usable ?? '—'}</td>
            <td className="table__td">{instance.Admission ? <DispatchCount fn={admission} pod={instance.Admission} /> : '—'}</td>
            <td className="table__td"><span className="replica-table__meta">{requestLabel(instance.Requests)}</span></td>
          </tr>)}</tbody>
        </table></div>
      </> : <div className="table-wrap"><table className="table"><thead className="table__head"><tr><th className="table__th">Name</th><th className="table__th">Status</th><th className="table__th">{isFunction ? 'Identifier' : 'Element'}</th>{isFunction && workload.PodType !== 'WebSocket' && <th className="table__th">Requests</th>}</tr></thead><tbody>{paged.items.map(instance => <tr key={instance.Name} className="table__row"><td className="table__td table__td--mono">{instance.Name}</td><td className="table__td">{instance.Lifecycle ?? instance.Status}</td><td className="table__td table__td--mono">{'Identity' in instance ? instance.Identity : instance.ElementId}</td>{isFunction && workload.PodType !== 'WebSocket' && <td className="table__td">{requestLabel(instance.Requests)}</td>}</tr>)}</tbody></table></div>}
      {instances.length === 0 && <p className="empty-state">No instances in the current snapshot.</p>}
      <Pagination total={filtered.length} page={paged.page} pages={paged.pages} onPage={setPage} />
      <h3 className="detail-panel__heading">Configuration</h3>
      <dl className="detail-panel__properties">{Object.entries(workload).filter(([key]) => !['Pods', 'RunningJobs', 'Name', 'Admission', 'Scaling'].includes(key)).map(([key, value]) => <div className="detail-panel__property" key={key}><dt className="detail-panel__term">{key.replace(/([a-z])([A-Z])/g, '$1 $2')}</dt><dd className="detail-panel__definition">{value === null ? 'Not configured' : typeof value === 'object' ? <pre className="detail-panel__code">{JSON.stringify(value, null, 2)}</pre> : String(value)}</dd></div>)}</dl>
  </>;
}
