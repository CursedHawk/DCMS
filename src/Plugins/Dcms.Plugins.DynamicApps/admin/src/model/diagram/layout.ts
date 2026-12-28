import { graphlib, layout as dagre } from '@dagrejs/dagre';
import type { AppConfig, Positions, TableDef } from '../../api';

export const NODE_WIDTH = 240;
export const HEAD_HEIGHT = 48;
export const ROW_HEIGHT = 24;
export const SHOWN_FIELDS = 12;
const GAP = 40;

export interface Box {
  x: number;
  y: number;
  width: number;
  height: number;
}

/**
 * Fixed, not measured: the lines and the arrangement need it before anything is drawn. `notes`: the
 * lines under the fields, about access and functions.
 */
export function heightOf(table: TableDef, expanded: boolean, notes = 0): number {
  const long = table.fields.length > SHOWN_FIELDS;
  const rows = long && !expanded ? SHOWN_FIELDS : table.fields.length;
  return HEAD_HEIGHT + Math.max(rows, 1) * ROW_HEIGHT + (long ? ROW_HEIGHT : 0) + 8 + notes * ROW_HEIGHT;
}

/** The largest text in which a table's name, on as many lines as it needs, still fits in its box. */
export function nameSize(name: string, height: number): number {
  const words = name.split(/\s+/);
  const fits = (size: number) => {
    const perLine = (NODE_WIDTH - 24) / (size * 0.7);
    let lines = 1;
    let used = 0;
    for (const { length } of words) {
      if (length > perLine) return false;
      if (used > 0 && used + 1 + length > perLine) {
        lines++;
        used = 0;
      }
      used += (used > 0 ? 1 : 0) + length;
    }
    return lines * size * 1.1 <= height - 16;
  };
  for (let size = 64; size > 20; size -= 2) if (fits(size)) return size;
  return 20;
}

/** Every table placed anew: related ones side by side, unrelated ones out of the way. */
export function arrange(config: AppConfig, height: (table: TableDef) => number): Positions {
  const graph = new graphlib.Graph({ multigraph: true });
  graph.setGraph({ rankdir: 'LR', nodesep: GAP, ranksep: 120, marginx: 0, marginy: 0 });
  graph.setDefaultEdgeLabel(() => ({}));
  for (const table of config.tables) graph.setNode(table.id, { width: NODE_WIDTH, height: height(table) });
  for (const r of config.relationships) {
    if (r.sourceTableId !== r.targetTableId && graph.hasNode(r.sourceTableId) && graph.hasNode(r.targetTableId)) {
      graph.setEdge(r.sourceTableId, r.targetTableId, {}, r.id);
    }
  }
  dagre(graph);
  const columns = new Map<number, { id: string; top: number; height: number }[]>();
  for (const table of config.tables) {
    const { x, y } = graph.node(table.id) as { x: number; y: number };
    const size = height(table);
    const column = columns.get(x) ?? [];
    columns.set(x, [...column, { id: table.id, top: y - size / 2, height: size }]);
  }
  return shapely([...columns].sort(([a], [b]) => a - b).map(([, column]) => column.sort((a, b) => a.top - b.top)));
}

/** As wide for its height as the space a diagram usually has. */
const SHAPE = 1.4;
const COLUMN = NODE_WIDTH + 120;

/**
 * Columns of related tables, the too tall ones split side by side. Where most tables refer to the
 * same few, as in a personnel system, they would otherwise make one column nobody can take in.
 */
function shapely(columns: { id: string; top: number; height: number }[][]): Positions {
  const tall = (column: { height: number }[]) => column.reduce((sum, t) => sum + t.height + GAP, -GAP);
  const top = Math.min(...columns.flat().map((t) => t.top));
  const spread = Math.max(...columns.flat().map((t) => t.top + t.height)) - top;
  // Fine as it is: each table beside the ones it is related to.
  if (columns.length * COLUMN * SHAPE >= spread) {
    return Object.fromEntries(columns.flatMap((column, i) => column.map((t) => [t.id, { x: i * COLUMN, y: Math.round(t.top - top) }])));
  }
  const split = (limit: number) => columns.flatMap((column) => {
    const parts: (typeof column)[] = [[]];
    for (const t of column) {
      if (parts.at(-1)!.length > 0 && tall([...parts.at(-1)!, t]) > limit) parts.push([]);
      parts.at(-1)!.push(t);
    }
    return parts;
  });
  let limit = spread;
  let parts = columns;
  while (parts.length * COLUMN < limit * SHAPE && parts.some((p) => p.length > 1)) {
    limit *= 0.9;
    parts = split(limit);
  }
  const most = Math.max(...parts.map(tall));
  return Object.fromEntries(parts.flatMap((part, i) => {
    let y = (most - tall(part)) / 2;
    return part.map((t) => {
      const at = { x: i * COLUMN, y: Math.round(y) };
      y += t.height + GAP;
      return [t.id, at];
    });
  }));
}

const overlap = (a: Box, b: Box) =>
  a.x < b.x + b.width + GAP && b.x < a.x + a.width + GAP && a.y < b.y + b.height + GAP && b.y < a.y + a.height + GAP;

/** The box, moved down past whatever it would cover. */
export function free(box: Box, others: Iterable<Box>): Box {
  const all = [...others];
  const at = { ...box };
  for (let hit = all.find((b) => overlap(at, b)); hit; hit = all.find((b) => overlap(at, b))) at.y = hit.y + hit.height + GAP;
  return at;
}

/**
 * Where each table stands: where the team put it, or for one nobody has placed (new, made by the
 * assistant) the first free spot beside a table it is related to. Placed ones never move for it.
 */
export function place(config: AppConfig, saved: Positions, height: (table: TableDef) => number): Positions {
  const placed = config.tables.filter((t) => saved[t.id]);
  if (placed.length === 0) return arrange(config, height);
  const boxes = new Map(placed.map((t) => [t.id, { ...saved[t.id]!, width: NODE_WIDTH, height: height(t) }]));
  for (const table of config.tables) {
    if (boxes.has(table.id)) continue;
    const near = config.relationships
      .map((r) => (r.sourceTableId === table.id ? r.targetTableId : r.targetTableId === table.id ? r.sourceTableId : null))
      .map((id) => (id === null ? undefined : boxes.get(id)))
      .find((box) => box !== undefined);
    const all = [...boxes.values()];
    const spot: Box = near
      ? { x: near.x + near.width + 120, y: near.y, width: NODE_WIDTH, height: height(table) }
      : { x: Math.min(...all.map((b) => b.x)), y: Math.max(...all.map((b) => b.y + b.height)) + GAP, width: NODE_WIDTH, height: height(table) };
    boxes.set(table.id, free(spot, all));
  }
  return Object.fromEntries([...boxes].map(([id, { x, y }]) => [id, { x, y }]));
}
