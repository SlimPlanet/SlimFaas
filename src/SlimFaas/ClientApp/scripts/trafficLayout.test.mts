import test from 'node:test';
import assert from 'node:assert/strict';
import { makeFixtures, makePyramidFixture, pyramidFrame, pyramidWave, PYRAMID_INTERVAL } from '../src/lib/fixtures.ts';
import { buildTopology, eventPath, jobQueues, observedFunctions, pyramidColumns, type MapGroup } from '../src/lib/topology.ts';
import { messageKind, SPEEDS } from '../src/lib/traffic.ts';
import { CLEARANCE, pointAlong, TrafficRoutes, type RoutePoint } from '../src/lib/trafficRoutes.ts';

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

// Bound the entire curve independently of the animation's length lookup. Subdivide until
// the bounds of each subcurve's control points clear the expanded box.
function curveClear(a: RoutePoint, c: RoutePoint, b: RoutePoint, box: MapGroup, depth = 0): boolean {
  if (Math.max(a.x, c.x, b.x) <= box.x - CLEARANCE || Math.min(a.x, c.x, b.x) >= box.x + box.width + CLEARANCE ||
      Math.max(a.y, c.y, b.y) <= box.y - CLEARANCE || Math.min(a.y, c.y, b.y) >= box.y + box.height + CLEARANCE) return true;
  if (depth >= 12) return false;
  const mid = (p: RoutePoint, q: RoutePoint) => ({ x: (p.x + q.x) / 2, y: (p.y + q.y) / 2 });
  const left = mid(a, c), right = mid(c, b), center = mid(left, right);
  return curveClear(a, left, center, box, depth + 1) && curveClear(center, right, b, box, depth + 1);
}

function routeClear(path: RoutePoint[], box: MapGroup) {
  for (let i = 1; i < path.length; i++) {
    if (path[i].control) {
      if (!curveClear(path[i - 1], path[i], path[i + 1], box)) return false;
      i++;
    } else if (!clear(path[i - 1], path[i], box)) return false;
  }
  return true;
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
      for (const box of groups) {
        if (box !== group && box !== hub) assert.ok(routeClear(path, box), group.id + ' hits ' + box.id);
      }
    }
  }
});

test('a rounded detour is cached across status changes and invalidated by a new obstruction', () => {
  const start = { x: 0, y: 0, owner: 'a' }, end = { x: 200, y: 0, owner: 'b' };
  const routes = new TrafficRoutes();
  const obstacle = { ...map(0).groups[0], x: 60, y: -20, width: 40, height: 50 };
  assert.deepEqual(routes.between(start, end), [start, end]);
  routes.update([obstacle]);
  const path = routes.between(start, end);
  assert.equal(path.filter(p => p.control).length, 2);
  assert.ok(path.every(p => p.y <= 0), 'take the shorter detour above the box');
  assert.ok(routeClear(path, obstacle));
  routes.update([{ ...obstacle, status: 'changed' }]);
  assert.equal(routes.between(start, end), path);
  const secondary = { ...obstacle, id: 'additional', x: 125, y: -65, height: 49 };
  routes.update([obstacle, secondary]);
  const other = routes.between(start, end);
  assert.ok(other.some(p => p.control), 'a tight exit still permits a smaller bend');
  assert.ok(routeClear(other, obstacle) && routeClear(other, secondary));
  routes.update([]);
  assert.deepEqual(routes.between(start, end), [start, end]);
});

test('turns extend along open legs and tighten when the same sweep would cut through a box', () => {
  const start = { x: 0, y: 0, owner: 'a' }, end = { x: 2000, y: 0, owner: 'b' };
  const routes = new TrafficRoutes();
  const wide = { ...map(0).groups[0], x: 400, y: -50, width: 1200, height: 100 };
  routes.update([wide]);
  const path = routes.between(start, end);
  assert.ok(path[1].control && path.at(-2)?.control, 'both curves reach the endpoints');
  assert.ok(path[2].x - path[1].x > 500, 'the former 140-unit cap no longer limits a gentle turn');
  assert.ok(routeClear(path, wide));

  const tall = { ...wide, y: -300, height: 600 };
  routes.update([tall]);
  const tight = routes.between(start, end);
  assert.ok(!tight[1].control && tight[2].control);
  assert.ok(routeClear(tight, tall));
  assert.deepEqual(routes.between(end, start), [...tight].reverse());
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

test('a moving marker stays on the quadratic curve and covers equal distances in both directions', () => {
  const path: RoutePoint[] = [{ x: 0, y: 0 }, { x: 0, y: 100, control: true }, { x: 100, y: 100 }];
  const reverse = [...path].reverse();
  const samples = Array.from({ length: 21 }, (_, i) => pointAlong(path, i / 20));
  assert.deepEqual(samples[0], path[0]);
  assert.deepEqual(samples.at(-1), path[2]);
  for (const [i, p] of samples.entries()) {
    const back = pointAlong(reverse, 1 - i / 20);
    assert.ok(Math.hypot(back.x - p.x, back.y - p.y) < 1e-8);
    assert.ok(Math.abs(Math.sqrt(p.x) + Math.sqrt(100 - p.y) - 10) < 1e-8);
    if (i) {
      const d = Math.hypot(p.x - samples[i - 1].x, p.y - samples[i - 1].y);
      assert.ok(d > 8 && d < 8.25);
    }
  }
});

test('both live simulations traverse all jobs and functions with clear rounded routes', () => {
  for (const count of [50, 100]) {
    const fixture = makePyramidFixture(count);
    const model = map(count);
    const routes = new TrafficRoutes();
    routes.update(model.groups);
    const calls = new Set<string>(), targets = new Set<string>();
    for (let i = 0; i < count; i++) {
      const events = pyramidWave(fixture, i);
      for (const event of events) {
        const ids = eventPath(model, event);
        assert.equal(ids.length, 2);
        if (event.Type === 'request_in') calls.add(ids[0]);
        else targets.add(ids[1]);
      }
    }
    assert.equal(calls.size, count);
    assert.equal(targets.size, count);
    const hub = model.byId.get('slimfaas:slimfaas') as MapGroup;
    const groups = model.groups.filter(g => ['function', 'job', 'queue'].includes(g.kind));
    assert.equal(groups.filter(g => g.kind === 'function').at(-1)!.label, 'worker-' + count);
    for (const group of groups) {
      const path = routes.between(center(hub), center(group));
      assert.ok(path.length >= 2);
      for (const box of model.groups) if (box !== group && box !== hub) {
        assert.ok(routeClear(path, box), group.id + ' hits ' + box.id);
      }
    }
  }
});

test('simulated messages wait in each job and function queue before reaching the matching instance', () => {
  for (const count of [15, 50, 100]) {
    const fixture = makePyramidFixture(count);
    const topology = map(count);
    const waiting = new Map<string, { tick: number; queue: string }>();
    const delivered = new Set<string>();
    for (let tick = 0; tick < count + 5; tick++) {
      const { activity, jobs, queues } = pyramidFrame(fixture, tick, 'queues');
      assert.deepEqual(observedFunctions(fixture.functions, activity), []);
      for (const event of activity) {
        assert.equal(messageKind(event), 'queue');
        const queue = 'queue:' + event.QueueName;
        const [from, to] = eventPath(topology, event);
        assert.ok(event.ElementId);
        if (event.Type === 'enqueue') {
          assert.deepEqual([from, to], ['node:slimfaas-0', queue]);
          waiting.set(event.ElementId, { tick, queue });
        } else {
          assert.equal(event.Type, 'dequeue');
          const entry = waiting.get(event.ElementId);
          assert.ok(entry && entry.queue === queue);
          assert.ok((tick - entry.tick) * PYRAMID_INTERVAL > SPEEDS.Slow);
          waiting.delete(event.ElementId);
          assert.equal(from, queue);
          const parent = topology.byId.get(to)!.parent;
          assert.equal(parent, (queue.startsWith('queue:job:') ? 'job:' : 'function:') + event.Target);
          delivered.add(from);
        }
      }
      for (const q of [...queues, ...jobQueues(jobs)]) {
        const elements = [...waiting.values()].filter(item => item.queue === 'queue:' + q.Name);
        assert.equal(q.Length, elements.length);
      }
    }
    assert.equal(delivered.size, count * 2);
    const mixed = pyramidFrame(fixture, 5, 'mixed').activity;
    assert.deepEqual(new Set(mixed.map(e => e.Type)), new Set(['request_in', 'request_out', 'enqueue', 'dequeue']));
    assert.equal(new Set(mixed.map(e => e.Id)).size, mixed.length);
  }
});
