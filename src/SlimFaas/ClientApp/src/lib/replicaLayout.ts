import type { MapGroup, MapNode, Topology } from './topology.ts';

export interface ReplicaGrid {
  columns: number;
  capacity: number;
  roomy: boolean;
}

// Reserve a small, bounded amount of headroom. A configured maximum is a hint,
// never a reason to allocate a grid with millions of empty cells.
function grid(count: number, maximum?: number | null): ReplicaGrid {
  const hint = maximum && Number.isSafeInteger(maximum) && maximum > 0 ? maximum : 8;
  const roomy = count <= 8;
  const columns = roomy ? (hint === 3 && count <= 3 ? 3 : 4) : Math.max(6, Math.ceil(Math.sqrt(count)));
  const reserve = Math.max(count, Math.min(hint, roomy ? 8 : columns * columns));
  return { columns, capacity: columns * Math.ceil(reserve / columns), roomy };
}

function size(group: MapGroup, layout: ReplicaGrid) {
  group.grid = layout;
  group.width = layout.roomy ? 260 : Math.max(260, layout.columns * 34 + 60);
  const rows = layout.capacity / layout.columns;
  group.height = layout.roomy ? 194 + (rows - 1) * 65 : rows * 34 + 160;
}

/** Preserve the cells of surviving pods before assigning free cells to arrivals.
 * Only the last committed map is needed, even after a long rolling deployment. */
export function placeReplicas(group: MapGroup, previous: Topology | undefined, maximum?: number | null) {
  const prior = previous?.byId.get(group.id) as MapGroup | undefined;
  const layout = prior?.grid ?? grid(group.children.length, maximum);
  size(group, layout);
  const taken = new Set<number>();
  for (const child of group.children) {
    const slot = previous?.byId.get(child.id)?.slot;
    if (slot !== undefined) { child.slot = slot; taken.add(slot); }
  }
  let free = 0;
  const overflow = new Map<number, MapNode[]>();
  const first: MapNode[] = [];
  for (const child of group.children) {
    if (child.slot === undefined) {
      while (taken.has(free)) free++;
      child.slot = free++;
    }
    const slot = child.slot;
    if (slot < layout.capacity) { place(child, slot, layout); first.push(child); continue; }
    // Additional blocks double in size, so even a sudden large scale-up only
    // needs logarithmically many boxes. Empty blocks retain no actors or state.
    const block = Math.floor(Math.log2(1 + Math.floor((slot - layout.capacity) / 16)));
    const children = overflow.get(block) ?? [];
    children.push(child);
    overflow.set(block, children);
  }
  group.extraReplicas = group.children.length - first.length;
  group.children = first;
  const extra: MapGroup[] = [];
  for (const [block, children] of overflow) {
    const capacity = 16 * 2 ** block;
    const start = layout.capacity + capacity - 16;
    const columns = 2 ** Math.ceil(Math.log2(capacity) / 2);
    const tile: MapGroup = { ...group, id: 'replicas:' + block + '/' + group.id,
      continuationOf: group.id, children };
    size(tile, { columns, capacity, roomy: block === 0 });
    for (const child of children) {
      child.tile = tile.id;
      place(child, child.slot! - start, tile.grid!);
    }
    extra.push(tile);
  }
  return extra;
}

function place(child: MapNode, slot: number, layout: ReplicaGrid) {
  const { columns, roomy } = layout;
  child.x = roomy ? (slot % columns + .5) * 260 / columns : 30 + slot % columns * 34;
  child.y = (roomy ? 115 : 125) + Math.floor(slot / columns) * (roomy ? 65 : 34);
}

/** Extra replicas do not participate in pyramid layout. Reuse occupied blocks
 * first, then extend the map to the right without displacing another workload. */
export function appendReplicaGroups(groups: MapGroup[], extra: MapGroup[], previous: Topology | undefined,
  bounds: { width: number; height: number }) {
  const gap = 45;
  const pending: MapGroup[] = [], placed: MapGroup[] = [];
  for (const tile of extra) {
    const prior = previous?.byId.get(tile.id);
    if (!prior || prior.x < bounds.width) pending.push(tile);
    else { tile.x = prior.x; tile.y = prior.y; placed.push(tile); }
  }
  for (const tile of pending) {
    const owner = groups.find(g => g.id === tile.continuationOf)!;
    tile.x = bounds.width + gap;
    tile.y = owner.y;
    for (const other of placed.sort((a, b) => a.x - b.x)) {
      if (other.y + other.height + gap <= tile.y ||
          tile.y + tile.height + gap <= other.y || tile.x + tile.width + gap <= other.x) continue;
      tile.x = Math.max(tile.x, other.x + other.width + gap);
    }
    placed.push(tile);
  }
  for (const tile of extra) {
    groups.push(tile);
    bounds.width = Math.max(bounds.width, tile.x + tile.width + gap);
    bounds.height = Math.max(bounds.height, tile.y + tile.height + gap);
  }
}
