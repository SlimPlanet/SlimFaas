import test from 'node:test';
import assert from 'node:assert/strict';
import { makeFixtures, makePyramidFixture } from '../src/lib/fixtures.ts';
import { buildTopology, jobQueues, pyramidColumns, type MapGroup } from '../src/lib/topology.ts';
import { CLEARANCE, pointAlong, TrafficRoutes } from '../src/lib/trafficRoutes.ts';

test('columns grow from a three-box tip, including the small and incomplete cases', () => {
  for (const [count, expected] of new Map([
    [0, []], [1, [1]], [2, [2]], [3, [3]], [4, [1, 3]], [5, [2, 3]], [6, [2, 4]],
    [7, [3, 4]], [8, [3, 5]], [9, [3, 6]], [12, [3, 4, 5]], [15, [3, 5, 7]], [24, [3, 5, 7, 9]],
  ])) assert.deepEqual(pyramidColumns(count), expected);
  for (let count = 7; count <= 1000; count++) {
    const sizes = pyramidColumns(count);
    assert.equal(sizes[0], 3);
    assert.equal(sizes.reduce((a, b) => a + b), count);
    assert.ok(sizes.every((size, i) => !i || size > sizes[i - 1]));
  }
});

function map(functions: number, jobs = functions) {
  const f = makePyramidFixture(Math.max(functions, jobs));
  const left = f.jobs.slice(0, jobs);
  return buildTopology(f.functions.slice(0, functions), left, [...jobQueues(left), ...f.queues.slice(0, functions)], f.slimFaasNodes);
}

const center = (g: MapGroup) => ({ x: g.x + g.width / 2, y: g.y + g.height / 2, owner: g.id });

test('independent columns are centered, mirrored and include the paired queue and instance rectangles', () => {
  for (const [functions, jobs] of [[0, 0], [1, 0], [0, 4], [3, 9], [6, 25], [15, 15], [25, 25], [50, 2], [100, 100]]) {
    const { groups, width, height, byId } = map(functions, jobs);
    const hub = center(byId.get('slimfaas:slimfaas') as MapGroup);
    if (functions === 25 && jobs === 25) assert.ok(height < 7350 / 2);
    for (const [i, group] of groups.entries()) {
      assert.ok(group.x >= 0 && group.y >= 0 && group.x + group.width <= width && group.y + group.height <= height);
      for (const other of groups.slice(i + 1)) {
        assert.ok(group.x + group.width <= other.x || other.x + other.width <= group.x ||
          group.y + group.height <= other.y || other.y + other.height <= group.y, group.id + ' overlaps ' + other.id);
      }
    }
    for (const kind of ['job', 'function']) {
      const columns = new Map<number, MapGroup[]>();
      for (const w of groups.filter(g => g.kind === kind)) {
        const q = byId.get('queue:' + (kind === 'job' ? 'job:' : '') + w.label) as MapGroup;
        const x = center(w).x, direction = kind === 'job' ? -1 : 1;
        assert.ok((center(q).x - hub.x) * direction > 0);
        assert.equal((x - center(q).x) * direction, w.width / 2 + 28 + q.width / 2);
        assert.equal(center(q).y, center(w).y);
        if (!columns.has(x)) columns.set(x, []);
        columns.get(x)!.push(w);
      }
      const ordered = [...columns.values()].sort((a, b) => Math.abs(center(a[0]).x - hub.x) - Math.abs(center(b[0]).x - hub.x));
      assert.deepEqual(ordered.map(c => c.length), pyramidColumns(kind === 'job' ? jobs : functions));
      for (const column of ordered) {
        assert.equal(center(column[0]).y + center(column.at(-1)!).y, 2 * hub.y);
      }
    }
    if (jobs === functions) {
      const left = groups.filter(g => g.kind === 'job'), right = groups.filter(g => g.kind === 'function');
      left.forEach((g, i) => {
        assert.equal(center(g).x + center(right[i]).x, 2 * hub.x);
        assert.equal(g.y, right[i].y);
      });
    }
  }
});

test('large groups reserve their full area and late queues do not reorder the pyramids', () => {
  const f = makePyramidFixture(8);
  const large = makeFixtures(225, 144);
  const functions = [large.functions[0], ...f.functions];
  const jobs = [large.jobs[0], ...f.jobs];
  const queues = [...jobQueues(jobs), ...f.queues];
  const before = buildTopology(functions, jobs, queues, f.slimFaasNodes);
  const after = buildTopology([...functions].reverse(), [...jobs].reverse(), [...queues, ...large.queues],
    f.slimFaasNodes, [], ['job:orphan', 'removed-function']);
  for (const group of before.groups) {
    const next = after.byId.get(group.id)!;
    assert.deepEqual([next.x, next.y], [group.x, group.y]);
  }
  for (const group of after.groups) {
    for (const child of group.children) {
      assert.ok(child.x > group.x && child.x < group.x + group.width);
      assert.ok(child.y > group.y && child.y < group.y + group.height);
    }
    for (const other of after.groups) if (group !== other) {
      assert.ok(group.x + group.width <= other.x || other.x + other.width <= group.x ||
        group.y + group.height <= other.y || other.y + other.height <= group.y);
    }
  }
});

// Independent separating-axis check against each expanded rectangle, including the spaces between frames.
function clear(a: { x: number; y: number }, b: { x: number; y: number }, box: MapGroup) {
  const { x, y } = center(box);
  const w = box.width / 2 + CLEARANCE, h = box.height / 2 + CLEARANCE;
  if (Math.max(a.x, b.x) <= x - w || Math.min(a.x, b.x) >= x + w ||
      Math.max(a.y, b.y) <= y - h || Math.min(a.y, b.y) >= y + h) return true;
  const dx = b.x - a.x, dy = b.y - a.y;
  return Math.abs(dx * (a.y - y) - dy * (a.x - x)) >= Math.abs(dx) * h + Math.abs(dy) * w - 1e-8;
}

test('routes to groups and replicas clear every intervening workload, queue and store in both directions', () => {
  const { groups, byId } = map(50, 25);
  const hub = byId.get('slimfaas:slimfaas') as MapGroup;
  const routes = new TrafficRoutes();
  routes.update(groups);
  const endpoints = (g: MapGroup) => [center(g), ...g.children.map(({ x, y }) => ({ x, y, owner: g.id }))];
  for (const group of groups.filter(g => g !== hub)) {
    for (const [i, end] of endpoints(group).entries()) {
      const start = endpoints(hub)[i];
      const path = routes.between(start, end);
      assert.deepEqual(path[0], start);
      assert.deepEqual(path.at(-1), end);
      assert.deepEqual(routes.between(end, start), [...path].reverse());
      for (let j = 1; j < path.length; j++) for (const box of groups) {
        if (box !== group && box !== hub) assert.ok(clear(path[j - 1], path[j], box), group.id + ' hits ' + box.id);
      }
    }
  }
});

test('the shortest clear detour is cached across status changes and invalidated by a new obstruction', () => {
  const start = { x: 0, y: 0, owner: 'a' }, end = { x: 200, y: 0, owner: 'b' };
  const routes = new TrafficRoutes();
  const obstacle = { ...map(0).groups[0], x: 60, y: -20, width: 40, height: 50 };
  assert.deepEqual(routes.between(start, end), [start, end]);
  routes.update([obstacle]);
  const path = routes.between(start, end);
  assert.deepEqual(path, [start, { x: 47, y: -33 }, { x: 113, y: -33 }, end]);
  routes.update([{ ...obstacle, status: 'changed' }]);
  assert.equal(routes.between(start, end), path);
  const secondary = { ...obstacle, id: 'additional', x: 125, y: -65, height: 49 };
  routes.update([obstacle, secondary]);
  const other = routes.between(start, end);
  assert.ok(other.length > 2);
  assert.ok(other.slice(1).every((p, i) => clear(other[i], p, obstacle) && clear(other[i], p, secondary)));
  routes.update([]);
  assert.deepEqual(routes.between(start, end), [start, end]);
});

test('motion follows distance, regardless of the number and length of segments', () => {
  const path = [{ x: 0, y: 0 }, { x: 3, y: 4 }, { x: 3, y: 19 }];
  assert.deepEqual(pointAlong(path, 0), path[0]);
  assert.deepEqual(pointAlong(path, 0.25), path[1]);
  assert.deepEqual(pointAlong(path, 0.5), { x: 3, y: 9 });
  assert.deepEqual(pointAlong(path, 1), path[2]);
});

test('multi-hop routes keep the hub once and collapse duplicate positions', () => {
  const groups = map(15).groups;
  const routes = new TrafficRoutes();
  routes.update(groups);
  const a = center(groups.find(g => g.kind === 'job')!);
  const hub = center(groups.find(g => g.kind === 'slimfaas')!);
  const b = center(groups.find(g => g.kind === 'function')!);
  const whole = routes.through([a, hub, hub, b]);
  assert.deepEqual(whole, [...routes.between(a, hub), ...routes.between(hub, b).slice(1)]);
  assert.deepEqual(routes.through([a, a]), []);
  assert.equal(routes.through([a, b]), routes.between(a, b));
});
