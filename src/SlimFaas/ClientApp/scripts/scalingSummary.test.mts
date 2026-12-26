import test from 'node:test';
import assert from 'node:assert/strict';
import { normalizePayload } from '../src/hooks/useStatusStream.ts';
import { scalingLabel, scalingSummary } from '../src/lib/scalingSummary.ts';
import { buildTopology } from '../src/lib/topology.ts';

const up = { action: 'ScaleUp', current: 1, target: 3, reason: 'HttpDemand', httpDemand: 18, perPod: 8 };

test('a scaling decision is distinct from observed readiness, even after the replicas are ready', () => {
  const snapshot = normalizePayload({ functions: [{ name: 'worker', numberReady: 3, numberRequested: 3,
    scaling: { ...up, query: 'private' }, pods: [{ name: 'a', ready: true }] }] });
  assert.doesNotMatch(JSON.stringify(snapshot), /private/);
  const model = buildTopology(snapshot.Functions, [], [], []);
  const group = model.byId.get('function:worker')!;
  assert.equal(group.status, 'Ready · 3 / 3 ready');
  assert.deepEqual(group.scaling, { action: 'ScaleUp', heading: '↑ Scale up · 1 → 3', detail: '18 requests · 8 per pod' });
  assert.equal(model.byId.get('pod:worker/a')!.scaling, undefined);
});

test('show the configured stabilization window, zero demand and the minimum at each step', () => {
  const hold = { Action: 'Hold', Current: 3, Target: 3, Reason: 'Stabilization', HttpDemand: 0, WindowSeconds: 5, Minimum: 1 };
  const down = { ...hold, Action: 'ScaleDown', Target: 2 };
  const last = { ...down, Current: 2, Target: 1, Reason: 'Minimum' };
  const labels = [hold, down, last, { ...last, Action: 'Stable', Current: 1 }].map(s => scalingLabel(scalingSummary(s)!));
  assert.deepEqual(labels.map(s => [s.heading, s.detail]), [
    ['Hold · 3 pods', '5 s stabilization window'],
    ['↓ Scale down · 3 → 2', '0 requests · 5 s stabilization window'],
    ['↓ Scale down · 2 → 1', '0 requests · Minimum 1 pod'],
    ['Stable · 1 pod', 'Minimum reached'],
  ]);
});

test('pending and failed changes are not presented as accepted decisions', () => {
  for (const action of ['Pending', 'Failed']) {
    const label = scalingLabel(scalingSummary({ ...up, action, reason: 'Metrics' })!);
    assert.equal(label.heading, `Scale ${action.toLowerCase()} · 1 → 3`);
    assert.equal(label.detail, 'Scaling metrics');
  }
});

test('a scaling policy period is not a stabilization window or a countdown', () => {
  const limit = scalingSummary({ ...up, reason: 'PolicyLimited', windowSeconds: 30 })!;
  assert.equal(scalingLabel(limit).detail, 'Scaling policy · 30 s period');
  assert.equal(scalingLabel({ ...limit, WindowSeconds: null }).detail, 'Scaling policy limit');
});

test('ignore malformed or missing decisions and never invent a numeric reason', () => {
  for (const invalid of [null, undefined, {}, { ...up, reason: 'private' }, { ...up, action: 'constructor' },
    { ...up, current: -1 }, { ...up, target: 1.5 }, { ...up, target: 0 }, { ...up, action: 'Hold' }])
    assert.equal(scalingSummary(invalid), undefined);
  const fn = normalizePayload({ Functions: [{ Name: 'old', NumberReady: 1, NumberRequested: 3 }] }).Functions;
  assert.equal(buildTopology(fn, [], [], []).byId.get('function:old')!.scaling, undefined);
  assert.equal(scalingLabel(scalingSummary({ ...up, perPod: 0, httpDemand: 1 })!).detail, '1 request');
  assert.equal(scalingLabel(scalingSummary({ ...up, httpDemand: -1 })!).detail, 'HTTP demand');
});
