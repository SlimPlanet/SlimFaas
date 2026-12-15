import type { MapGroup } from './topology.ts';

interface Point { x: number; y: number }
interface Endpoint extends Point { owner: string }
interface Obstacle { id: string; left: number; right: number; top: number; bottom: number }

// Less than half the narrowest gap (28 between a queue and its workload).
export const CLEARANCE = 13;
const MAX_PATHS = 4096;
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

/** A* on the visible corners of disjoint padded rectangles, with Euclidean distance as the lower bound. */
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

/** Reuse geometry across status-only snapshots. Coordinates also distinguish replica and overview routes. */
export class TrafficRoutes {
  private boxes: Obstacle[] = [];
  private paths = new Map<string, Point[]>();

  update(groups: MapGroup[]) {
    const boxes = groups.map(g => ({ id: g.id, left: g.x - CLEARANCE, right: g.x + g.width + CLEARANCE,
      top: g.y - CLEARANCE, bottom: g.y + g.height + CLEARANCE }));
    if (boxes.length === this.boxes.length && boxes.every((box, i) => {
      const old = this.boxes[i];
      return box.id === old.id && box.left === old.left && box.top === old.top && box.right === old.right && box.bottom === old.bottom;
    })) return;
    this.boxes = boxes;
    this.paths.clear();
  }

  between(a: Endpoint, b: Endpoint): Point[] {
    const key = (from: Point, to: Point) => `${from.x},${from.y}/${to.x},${to.y}`;
    const forward = key(a, b);
    const cached = this.paths.get(forward);
    if (cached) return cached;
    // Reuse the same detour for replies, including ties above and below a box.
    const reverse = this.paths.get(key(b, a));
    const path = reverse ? [...reverse].reverse() : route(a, b, this.boxes);
    if (this.paths.size >= MAX_PATHS) this.paths.delete(this.paths.keys().next().value!);
    this.paths.set(forward, path);
    return path;
  }

  through(positions: Endpoint[]): Point[] {
    const path: Point[] = [];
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

/** Bends do not introduce extra animation steps or change the duration of a trip. */
export function pointAlong(path: Point[], progress: number): Point {
  let total = 0;
  for (let i = 1; i < path.length; i++) total += distance(path[i - 1], path[i]);
  let remaining = progress * total;
  for (let i = 1; i < path.length; i++) {
    const a = path[i - 1], b = path[i], length = distance(a, b);
    if (length && remaining <= length) {
      const t = remaining / length;
      return { x: a.x + (b.x - a.x) * t, y: a.y + (b.y - a.y) * t };
    }
    remaining -= length;
  }
  return path[path.length - 1];
}
