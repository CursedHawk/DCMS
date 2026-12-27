import type { ConfigIssue, RelationshipDef, TableDef } from '../../api';
import { HEAD_HEIGHT, type Box } from './layout';

export type Side = 'left' | 'right';

/** One end of a line: a point on a table's side. */
export interface End {
  x: number;
  y: number;
  side: Side;
  many: boolean;
}

export interface Line {
  source: End;
  target: End;
}

/** Which records each end stands for: "many" deals point at "one" company. */
export function ends(kind: RelationshipDef['kind']): { source: boolean; target: boolean } {
  return { source: kind !== 'oneToOne', target: kind === 'manyToMany' };
}

/**
 * Where every relationship's line meets its tables: on the sides that face each other, spread
 * along the side in the order of what they lead to, so the lines of a busy table do not all
 * leave from one point.
 */
export function lines(relationships: RelationshipDef[], boxes: ReadonlyMap<string, Box>): Map<string, Line> {
  const out = new Map<string, Line>();
  const sides = new Map<string, { end: End; other: number }[]>();
  const attach = (table: string, end: End, other: number) => {
    const key = `${table}:${end.side}`;
    sides.set(key, [...(sides.get(key) ?? []), { end, other }]);
  };
  for (const r of relationships) {
    const a = boxes.get(r.sourceTableId);
    const b = boxes.get(r.targetTableId);
    if (!a || !b) continue;
    const many = ends(r.kind);
    const self = r.sourceTableId === r.targetTableId;
    // Side by side: the facing sides. One above the other: the same side of both, round the outside.
    const right = a.x + a.width <= b.x;
    const left = b.x + b.width <= a.x;
    const from: Side = left ? 'left' : 'right';
    const to: Side = right ? 'left' : 'right';
    const source: End = { x: from === 'left' ? a.x : a.x + a.width, y: 0, side: from, many: many.source };
    const target: End = { x: to === 'left' ? b.x : b.x + b.width, y: 0, side: to, many: many.target };
    out.set(r.id, { source, target });
    attach(r.sourceTableId, source, self ? -Infinity : b.y + b.height / 2);
    attach(r.targetTableId, target, self ? -Infinity : a.y + a.height / 2);
  }
  for (const [key, attached] of sides) {
    const box = boxes.get(key.slice(0, key.lastIndexOf(':')))!;
    const top = box.y + HEAD_HEIGHT / 2;
    const step = Math.min(24, (box.height - HEAD_HEIGHT / 2 - 12) / attached.length);
    attached.sort((a, b) => a.other - b.other).forEach(({ end }, i) => { end.y = top + step * (i + 0.5); });
  }
  return out;
}

export type TableState = 'new' | 'changed' | null;

/** How a table differs from what is live: made since, or changed in itself, its fields or indexes. */
export function stateOf(table: TableDef, live: TableDef[] | null): TableState {
  if (!live) return null;
  const was = live.find((x) => x.id === table.id);
  if (!was) return 'new';
  return JSON.stringify(was) === JSON.stringify(table) ? null : 'changed';
}

/** The problems of one table: an issue's path starts with the table's name. */
export function issuesOf(table: TableDef, issues: ConfigIssue[]): ConfigIssue[] {
  return issues.filter((i) => i.path === table.apiName || i.path.startsWith(`${table.apiName}.`));
}

/** The table under a point, the topmost first when two overlap. */
export function tableAt(point: { x: number; y: number }, boxes: ReadonlyMap<string, Box>): string | null {
  const hit = [...boxes].reverse().find(([, b]) => point.x >= b.x && point.x <= b.x + b.width && point.y >= b.y && point.y <= b.y + b.height);
  return hit?.[0] ?? null;
}
