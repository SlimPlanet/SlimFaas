import type { MapGroup } from './topology.ts';

interface Point { x: number; y: number }
/** A control point sits between the two tangencies of a quadratic turn, even on a reversed route. */
export interface RoutePoint extends Point { control?: true }
interface Endpoint extends Point { owner: string }
interface Obstacle { id: string; left: number; right: number; top: number; bottom: number }

// Less than half the narrowest gap (28 between a queue and its workload).
export const CLEARANCE = 13;
const TURN_ROOM = 26;
const MAX_PATHS = 4096;
const mix = (a: Point, b: Point, t: number) => ({ x: a.x + (b.x - a.x) * t, y: a.y + (b.y - a.y) * t });
const distance = (a: Point, b: Point) => Math.hypot(a.x - b.x, a.y - b.y);

/** Intersect the open rectangle. Tangents and travel along its padded edges are safe. */
function crosses(a: Point, b: Point, box: Obstacle) {
  if (Math.max(a.x, b.x) <= box.left || Math.min(a.x, b.x) >= box.right ||
      Math.max(a.y, b.y) <= box.top || Math.min(a.y, b.y) >= box.bottom) return false;
  const dx = b.x - a.x, dy = b.y - a.y;
  if (!dx || !dy) return true;
  const x1 = (box.left - a.x) / dx, x2 = (box.right - a.x) / dx;
  const y1 = (box.top - a.y) / dy, y2 = (box.bottom - a.y) / dy;
  return Math.max(Math.min(x1, x2), Math.min(y1, y2)) < Math.min(Math.max(x1, x2), Math.max(y1, y2));
}

/** A* on the visible corners of padded rectangles, with Euclidean distance as the lower bound. */
function shortestPath(start: Point, end: Point, obstacles: Obstacle[]): Point[] {
  const vertices = [start, end];
  for (const { left, right, top, bottom } of obstacles) {
    vertices.push({ x: left, y: top }, { x: left, y: bottom }, { x: right, y: top }, { x: right, y: bottom });
  }
  const costs = new Map<Point, number>([[start, 0]]);
  const previous = new Map<Point, Point>();
  const open = new Map<Point, number>([[start, distance(start, end)]]);
  while (open.size) {
    let current = start, best = Infinity;
    for (const [vertex, score] of open) {
      if (score < best) { current = vertex; best = score; }
    }
    if (current === end) {
      const path = [end];
      while (current !== start) { current = previous.get(current)!; path.push(current); }
      return path.reverse();
    }
    open.delete(current);
    const cost = costs.get(current)!;
    for (const next of vertices) {
      const candidate = cost + distance(current, next);
      if (candidate >= (costs.get(next) ?? Infinity) || obstacles.some(box => crosses(current, next, box))) continue;
      costs.set(next, candidate);
      previous.set(next, current);
      open.set(next, candidate + distance(next, end));
    }
  }
  return [];
}

function route(start: Endpoint, end: Endpoint, boxes: Obstacle[]) {
  // Start with a straight line. Add only obstacles that invalidate the current shortest
  // path. Once it clears the entire map, no path through the full graph can be shorter.
  let path: Point[] = [start, end];
  const blocked = new Set<Obstacle>();
  while (path.length) {
    const size = blocked.size;
    for (const box of boxes) {
      if (box.id === start.owner || box.id === end.owner || blocked.has(box)) continue;
      for (let i = 1; i < path.length; i++) {
        if (crosses(path[i - 1], path[i], box)) { blocked.add(box); break; }
      }
    }
    if (blocked.size === size) break;
    path = shortestPath(start, end, [...blocked]);
  }
  return path;
}

// The deviation of a quadratic from each of N equal-parameter chords is at most
// |a - 2c + b| / (4 N²). Inflate the obstacle by that bound so even the arcs
// between samples keep the full marker clearance.
function turnHits(a: Point, c: Point, b: Point, box: Obstacle) {
  if (Math.max(a.x, c.x, b.x) <= box.left || Math.min(a.x, c.x, b.x) >= box.right ||
      Math.max(a.y, c.y, b.y) <= box.top || Math.min(a.y, c.y, b.y) >= box.bottom) return false;
  const steps = 12;
  const error = Math.hypot(a.x - 2 * c.x + b.x, a.y - 2 * c.y + b.y) / (4 * steps * steps);
  const padded = expand(box, error);
  let prev = a;
  for (let i = 1; i <= steps; i++) {
    const point = quadratic(a, c, b, i / steps);
    if (crosses(prev, point, padded)) return true;
    prev = point;
  }
  return false;
}

function quadratic(a: Point, c: Point, b: Point, t: number) {
  return mix(mix(a, c, t), mix(c, b, t), t);
}

function roundCorners(path: Point[], room: number, boxes: Obstacle[]): RoutePoint[] {
  if (path.length <= 2) return path;
  const rounded: RoutePoint[] = [path[0]];
  for (let i = 1; i < path.length - 1; i++) {
    const a = path[i - 1], corner = path[i], b = path[i + 1];
    const incoming = distance(a, corner), outgoing = distance(corner, b);
    // Adjacent bends can meet at their shared midpoint. At a route endpoint
    // the whole leg is available. Limit imbalance to avoid a hook on short exits.
    const before = i === 1 ? incoming : incoming / 2;
    const after = i === path.length - 2 ? outgoing : outgoing / 2;
    const enter = Math.min(before, 2.5 * after), leave = Math.min(after, 2.5 * before);
    const dx = (a.x - corner.x) / incoming + (b.x - corner.x) / outgoing;
    const dy = (a.y - corner.y) / incoming + (b.y - corner.y) / outgoing;
    // The symmetric trim stays within the guide margin. Try the entire span
    // first, then narrow only this bend if the extra sweep would hit a box.
    const safe = Math.min(enter, leave, 4 * room / Math.hypot(dx, dy));
    const turn = (t: number) => ({
      start: mix(corner, a, (safe + (enter - safe) * t) / incoming),
      end: mix(corner, b, (safe + (leave - safe) * t) / outgoing),
    });
    const blocked = ({ start, end }: ReturnType<typeof turn>) => boxes.some(box => turnHits(start, corner, end, box));
    let bend = turn(1);
    if (blocked(bend)) {
      let low = 0, high = 1;
      for (let attempt = 0; attempt < 5; attempt++) {
        const mid = (low + high) / 2;
        if (blocked(turn(mid))) high = mid;
        else low = mid;
      }
      bend = turn(low);
    }
    if (distance(rounded[rounded.length - 1], bend.start) > 1e-8) rounded.push(bend.start);
    rounded.push({ ...corner, control: true }, bend.end);
  }
  const end = path[path.length - 1];
  if (distance(rounded[rounded.length - 1], end) > 1e-8) rounded.push(end);
  else rounded[rounded.length - 1] = end;
  return rounded;
}

function expand(box: Obstacle, room: number): Obstacle {
  return { id: box.id, left: box.left - room, right: box.right + room, top: box.top - room, bottom: box.bottom + room };
}

/** Reuse geometry across status-only snapshots. Coordinates also distinguish replica and overview routes. */
export class TrafficRoutes {
  private boxes: Obstacle[] = [];
  private guides: Obstacle[] = [];
  private paths = new Map<string, RoutePoint[]>();

  update(groups: MapGroup[]) {
    const boxes = groups.map(g => ({ id: g.id, left: g.x - CLEARANCE, right: g.x + g.width + CLEARANCE,
      top: g.y - CLEARANCE, bottom: g.y + g.height + CLEARANCE }));
    if (boxes.length === this.boxes.length && boxes.every((box, i) => {
      const old = this.boxes[i];
      return box.id === old.id && box.left === old.left && box.top === old.top && box.right === old.right && box.bottom === old.bottom;
    })) return;
    this.boxes = boxes;
    this.guides = boxes.map(box => expand(box, TURN_ROOM));
    this.paths.clear();
  }

  private connect(a: Endpoint, b: Endpoint): RoutePoint[] {
    if (!this.boxes.some(box => box.id !== a.owner && box.id !== b.owner && crosses(a, b, box))) return [a, b];
    // Wider guides leave space for tangent turns. Reduce the radius if they close a narrow exit.
    const obstacles = this.boxes.filter(box => box.id !== a.owner && box.id !== b.owner);
    const path = route(a, b, this.guides);
    if (path.length) return roundCorners(path, TURN_ROOM, obstacles);
    for (let room = TURN_ROOM / 2; room >= 1; room /= 2) {
      const narrow = route(a, b, this.boxes.map(box => expand(box, room)));
      if (narrow.length) return roundCorners(narrow, room, obstacles);
    }
    return route(a, b, this.boxes);
  }

  between(a: Endpoint, b: Endpoint): RoutePoint[] {
    const key = (from: Point, to: Point) => `${from.x},${from.y}/${to.x},${to.y}`;
    const forward = key(a, b);
    const cached = this.paths.get(forward);
    if (cached) return cached;
    // Reuse the same detour for replies, including ties above and below a box.
    const reverse = this.paths.get(key(b, a));
    const path = reverse ? [...reverse].reverse() : this.connect(a, b);
    if (this.paths.size >= MAX_PATHS) this.paths.delete(this.paths.keys().next().value!);
    this.paths.set(forward, path);
    return path;
  }

  through(positions: Endpoint[]): RoutePoint[] {
    const path: RoutePoint[] = [];
    for (let i = 1; i < positions.length; i++) {
      const a = positions[i - 1], b = positions[i];
      if (a.x === b.x && a.y === b.y) continue;
      const leg = this.between(a, b);
      if (!leg.length) return [];
      if (positions.length === 2) return leg;
      path.push(...(path.length ? leg.slice(1) : leg));
    }
    return path;
  }
}

// Cache arc lengths with the route, so the duration and speed are independent of its bends.
interface Step { index: number; t: number; length: number }
const lengths = new WeakMap<RoutePoint[], Step[]>();
function onSegment(path: RoutePoint[], index: number, t: number) {
  const a = path[index - 1], b = path[index];
  return b.control ? quadratic(a, b, path[index + 1], t) : mix(a, b, t);
}

function measure(path: RoutePoint[]) {
  const steps: Step[] = [];
  let length = 0, previous = path[0];
  for (let i = 1; i < path.length; i++) {
    const samples = path[i].control ? 24 : 1;
    for (let j = 1; j <= samples; j++) {
      const t = j / samples;
      const point = onSegment(path, i, t);
      length += distance(previous, point);
      steps.push({ index: i, t, length });
      previous = point;
    }
    if (path[i].control) i++;
  }
  lengths.set(path, steps);
  return steps;
}

export function pointAlong(path: RoutePoint[], progress: number): Point {
  if (path.length <= 1 || progress <= 0) return path[0];
  if (progress >= 1) return path[path.length - 1];
  if (path.length === 2) return mix(path[0], path[1], progress);
  const steps = lengths.get(path) ?? measure(path);
  const target = progress * steps[steps.length - 1].length;
  const i = steps.findIndex(step => step.length >= target);
  const step = steps[i], previous = steps[i - 1];
  const start = previous?.length ?? 0;
  const t = previous?.index === step.index ? previous.t : 0;
  const fraction = step.length === start ? 0 : (target - start) / (step.length - start);
  return onSegment(path, step.index, t + (step.t - t) * fraction);
}
