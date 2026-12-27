import { graphlib, layout as dagre } from '@dagrejs/dagre';
import type { AppConfig, Positions, TableDef } from '../../api';

export const NODE_WIDTH = 240;
export const HEAD_HEIGHT = 48;
export const ROW_HEIGHT = 24;
export const SHOWN_FIELDS = 12;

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

/** Every table placed anew: related ones side by side, unrelated ones out of the way. */
export function arrange(config: AppConfig, height: (table: TableDef) => number): Positions {
  const graph = new graphlib.Graph({ multigraph: true });
  graph.setGraph({ rankdir: 'LR', nodesep: 40, ranksep: 120, marginx: 0, marginy: 0 });
  graph.setDefaultEdgeLabel(() => ({}));
  for (const table of config.tables) graph.setNode(table.id, { width: NODE_WIDTH, height: height(table) });
  for (const r of config.relationships) {
    if (r.sourceTableId !== r.targetTableId && graph.hasNode(r.sourceTableId) && graph.hasNode(r.targetTableId)) {
      graph.setEdge(r.sourceTableId, r.targetTableId, {}, r.id);
    }
  }
  dagre(graph);
  return Object.fromEntries(config.tables.map((table) => {
    const { x, y } = graph.node(table.id) as { x: number; y: number };
    return [table.id, { x: Math.round(x - NODE_WIDTH / 2), y: Math.round(y - height(table) / 2) }];
  }));
}

const GAP = 40;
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
