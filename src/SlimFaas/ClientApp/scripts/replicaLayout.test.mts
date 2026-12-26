import test from 'node:test';
import assert from 'node:assert/strict';
import { fixtureEvents, makeFixtures } from '../src/lib/fixtures.ts';
import { buildTopology, eventPath, filterNodes, type MapGroup, type Topology } from '../src/lib/topology.ts';

const fixture = makeFixtures(1, 1);
const [fn] = fixture.functions;
const admission = { Mode: 'Strict' as const, Remaining: 0, Waiting: 0, Dispatches: 0, WindowSeconds: 30 };
function update(names: string[], previous?: Topology, observed = true) {
  const Pods = names.map((Name, i) => ({ ...fn.Pods![0], Name, Identity: 'address-' + i }));
  const functions = [{ ...fn, Pods, NumberReady: names.length, NumberRequested: names.length,
    Admission: observed ? admission : undefined }, { ...fn, Name: 'other' }];
  return buildTopology(functions, fixture.jobs, fixture.queues, fixture.slimFaasNodes, [], [], [], [], null, previous);
}
const pod = (label: string) => 'pod:' + fn.Name + '/' + label;
function compare(before: Topology, after: Topology) {
  for (const { id, x, y } of before.nodes) {
    const next = after.byId.get(id);
    if (next) assert.deepEqual([next.x, next.y], [x, y], id);
  }
  for (const [i, group] of after.groups.entries()) {
    assert.ok(group.x + group.width <= after.width && group.y + group.height <= after.height);
    for (const other of after.groups.slice(i + 1)) assert.ok(group.x + group.width <= other.x ||
      other.x + other.width <= group.x || group.y + group.height <= other.y || other.y + other.height <= group.y);
    for (const child of group.children) {
      assert.ok(child.x > group.x && child.x < group.x + group.width);
      assert.ok(child.y > group.y && child.y < group.y + group.height);
    }
    assert.equal(new Set(group.children.map(c => c.x + '/' + c.y)).size, group.children.length);
  }
}

test('scale, reorder and replace the middle pod without moving the others or retaining deleted actors', () => {
  const start = update(['b']);
  const three = update(['b', 'c', 'd'], start);
  const two = update(['d', 'b'], three, false);
  const replaced = update(['a', 'd', 'b'], two);
  const last = update(['d'], replaced);
  const empty = update([], last);
  const back = update(['new'], empty);
  compare(start, three);
  compare(three, two);
  compare(two, replaced);
  compare(replaced, last);
  compare(last, empty);
  compare(empty, back);
  assert.equal(two.byId.has(pod('c')), false);
  assert.equal(replaced.byId.get(pod('a'))!.slot, three.byId.get(pod('c'))!.slot);
  assert.equal(back.byId.get(pod('new'))!.slot, 0);
  assert.equal(update(['d']).byId.get(pod('d'))!.slot, 0, 'independent views do not share slots');
  assert.equal(start.byId.get(pod('b'))!.slot, 0);
});

test('overflow leaves the original cards and routes in place and preserves a single searchable function', () => {
  const names = Array.from({ length: 150 }, (_, i) => 'work-' + i.toString().padStart(3, '0'));
  let current = update([]);
  for (const count of [1, 4, 5, 8, 9, 25, 100, 150]) {
    const next = update(names.slice(0, count).reverse(), current);
    compare(current, next);
    current = next;
  }
  const last = names.at(-1)!;
  const tile = current.byId.get(current.byId.get(pod(last))!.tile!) as MapGroup;
  assert.equal(tile.continuationOf, 'function:' + fn.Name);
  assert.equal(filterNodes(current, fn.Name).filter(n => n.kind === 'function' && !n.parent).length, 1);
  assert.equal(current.nodes.filter(n => n.parent === tile.continuationOf).length, 150);
  const sparse = update([last], current);
  compare(current, sparse);
  assert.deepEqual(sparse.groups.filter(g => g.continuationOf).map(g => g.id), [tile.id]);
  assert.equal(eventPath(sparse, { ...fixtureEvents(3, 1)[0], TargetPod: last }).at(-1), pod(last));
  const added = update([...names.slice(0, 60), last], sparse);
  compare(sparse, added);
  assert.equal(update([], added).groups.some(g => g.continuationOf), false);
});

test('large initial inventories keep a dense grid through removals and source identity rotation', () => {
  const names = Array.from({ length: 100 }, (_, i) => 'worker-' + i);
  const hundred = update(names);
  const single = update([names[99]], hundred);
  compare(hundred, single);
  compare(single, update(names.slice().reverse(), single));
  assert.equal(hundred.groups.some(g => g.continuationOf), false);
});
