import test from 'node:test';
import assert from 'node:assert/strict';
import { normalizePayload } from '../src/hooks/useStatusStream.ts';
import { capacityLabel, dispatchShare, occupancy, podAdmission } from '../src/lib/admission.ts';
import { buildTopology } from '../src/lib/topology.ts';

const sample = { state: 'Paused', inFlight: 1, limit: 8, configured: 10, reported: 8, usable: 0, dispatches: 3,
  rule: { index: 1, value: 3, stopAt: 5, resumeAt: 1, query: 'private' },
  scrape: { mode: 'Pressure', reason: 'Waiting', intervalMs: 250, ageMs: 75, url: 'private' } };

test('the topology retains the reported decision separately from readiness and ignores private fields', () => {
  const snapshot = normalizePayload({ functions: [{ name: 'worker', admission: { mode: 'Strict', remaining: 4, waiting: 1, dispatches: 12, windowSeconds: 30 },
    pods: [{ name: 'a', status: 'Running', ready: true, admission: sample }] }] });
  assert.doesNotMatch(JSON.stringify(snapshot), /private/);
  const model = buildTopology(snapshot.Functions, [], [], []);
  const pod = model.byId.get('pod:worker/a')!;
  assert.equal(pod.lifecycle, 'Ready');
  assert.equal(capacityLabel(pod.admission!), 'Paused · 1/8 in flight · 0 usable');
  assert.equal(occupancy(pod.admission!), 1 / 8);
  assert.equal(pod.admission?.Rule?.Value, 3);
  assert.equal(pod.admission?.Scrape?.Reason, 'Waiting');
  assert.equal(dispatchShare(pod.admission!, pod.functionAdmission!), (0.25).toLocaleString(undefined, { style: 'percent' }));
  assert.equal(dispatchShare(pod.admission!, { ...pod.functionAdmission!, Dispatches: 0 }), '—');
});

test('missing, old or invalid observations never fabricate free slots or a share', () => {
  assert.equal(podAdmission(null), undefined);
  for (const invalid of [{ state: 'constructor' }, { state: 'toString' }, { usable: -1 }, { dispatches: Infinity }])
    assert.equal(podAdmission({ ...sample, ...invalid }), undefined);
  const stale = podAdmission({ ...sample, state: 'Stale', limit: null, inFlight: null, scrape: { ...sample.scrape, reason: 'invalid' } })!;
  assert.equal(occupancy(stale), 0);
  assert.equal(stale.Scrape?.Reason, null);
  assert.equal(capacityLabel(stale), 'Stale sample · ?/? in flight · 0 usable');
  const batch = { Mode: 'Global', PartitionCount: 1, RequestsPerSecond: 0, FastPathEnabled: true, FastPathActive: true,
    DelayMs: 0, CoalesceMs: 0, QueueItems: 0, QueueBytes: 0 };
  const nodes = normalizePayload({ SlimFaasNodes: [{ IsLocal: true, Batching: batch }, { IsLocal: false, Batching: batch },
    { IsLocal: true, Batching: { ...batch, QueueBytes: -1 } }, { Name: 'older' }] }).SlimFaasNodes!;
  assert.deepEqual(nodes.map(n => n.Batching), [batch, undefined, undefined, undefined]);
});
