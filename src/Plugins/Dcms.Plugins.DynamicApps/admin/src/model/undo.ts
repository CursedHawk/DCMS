import type { AppConfig, ChangeOperation, ConfigChange, TableDef } from '../api';

type Json = Record<string, unknown>;

/** Everything an app's configuration holds, by kind and id, with the table a field or index belongs to. */
function find(config: AppConfig, type: string, id?: string): { value: Json; table?: TableDef } | null {
  const at = <T extends { id: string }>(list: T[]) => list.find((x) => x.id === id);
  const inTable = (list: 'fields' | 'indexes') => {
    for (const table of config.tables) {
      const value = (table[list] as { id: string }[]).find((x) => x.id === id);
      if (value) return { value: value as unknown as Json, table };
    }
    return null;
  };
  const plain = (value: unknown) => (value ? { value: value as Json } : null);
  switch (type) {
    case 'settings': return plain(config.settings);
    case 'table': return plain(at(config.tables));
    case 'field': return inTable('fields');
    case 'index': return inTable('indexes');
    case 'relationship': return plain(at(config.relationships));
    case 'choiceSet': return plain(at(config.choiceSets));
    case 'view': return plain(at(config.views));
    default: return null;
  }
}

/** The merge patch that turns `now` into `was`: what is not there any more is null. */
function patch(was: Json, now: Json): Json {
  const out: Json = {};
  for (const key of new Set([...Object.keys(was), ...Object.keys(now)])) {
    const a = was[key] ?? null;
    const b = now[key] ?? null;
    if (same(a, b)) continue;
    out[key] = isObject(a) && isObject(b) ? patch(a, b) : a;
  }
  return out;
}

const isObject = (x: unknown): x is Json => typeof x === 'object' && x !== null && !Array.isArray(x);

/** Equal whatever the order of keys, and whether an absent value is left out or null. */
function same(a: unknown, b: unknown): boolean {
  return JSON.stringify(tidy(a)) === JSON.stringify(tidy(b));
}

const byText = (a: string, b: string) => a.localeCompare(b);

function tidy(x: unknown): unknown {
  if (Array.isArray(x)) return x.map(tidy);
  if (!isObject(x)) return x ?? null;
  return Object.fromEntries(Object.keys(x).sort(byText).filter((k) => (x[k] ?? null) !== null).map((k) => [k, tidy(x[k])]));
}

// What others refer to comes back first, and goes last.
const ORDER = ['choiceSet', 'table', 'relationship', 'field', 'index', 'view'];
const rank = (c: ConfigChange) => ORDER.indexOf(c.resourceType);

/**
 * The change set that takes `changes` back, given the configuration they were made to. What was
 * deleted returns under its own id, so the values records hold for it are found again. Null when
 * something in them cannot be made again (an old flow).
 */
export function inverseOf(before: AppConfig, changes: ConfigChange[]): ChangeOperation[] | null {
  if (changes.some((c) => c.resourceType === 'flow')) return null;
  const type = (c: ConfigChange) => c.resourceType as ChangeOperation['type'];
  const goneTables = new Set(changes.filter((c) => c.op === 'delete' && c.resourceType === 'table').map((c) => c.resourceId));
  const newTables = changes.filter((c) => c.op === 'create' && c.resourceType === 'table').map((c) => `${c.path}.`);
  const isPart = (c: ConfigChange) => c.resourceType === 'field' || c.resourceType === 'index';
  const reorder = new Set<TableDef>();

  const creates: ChangeOperation[] = [];
  for (const c of changes.filter((x) => x.op === 'delete').sort((a, b) => rank(a) - rank(b))) {
    const was = find(before, c.resourceType, c.resourceId);
    if (!was) return null;
    // A table comes back whole.
    if (was.table && goneTables.has(was.table.id)) continue;
    creates.push({ op: 'create', type: type(c), target: was.table?.id, value: was.value });
    if (c.resourceType === 'field') reorder.add(was.table!);
  }

  const updates: ChangeOperation[] = [];
  for (const c of changes.filter((x) => x.op === 'update')) {
    const { fieldOrder: was, ...old } = c.before as Json;
    const { fieldOrder: now, ...current } = c.after as Json;
    const value = patch(old, current);
    if (Object.keys(value).length > 0) updates.push({ op: 'update', type: type(c), target: c.resourceId, value });
    if (c.resourceType === 'table' && !same(was, now)) {
      const table = before.tables.find((x) => x.id === c.resourceId);
      if (table) reorder.add(table);
    }
  }

  const deletes = changes
    .filter((c) => c.op === 'create' && !(isPart(c) && newTables.some((path) => c.path.startsWith(path))))
    .sort((a, b) => rank(b) - rank(a))
    .map((c): ChangeOperation => ({ op: 'delete', type: type(c), target: c.resourceId }));

  // Last: an order names every field the table has by then.
  const orders = [...reorder].map((table): ChangeOperation => (
    { op: 'update', type: 'table', target: table.id, value: { fieldOrder: table.fields.map((f) => f.id) } }));
  return [...creates, ...updates, ...deletes, ...orders];
}

/**
 * Whether everything `changes` touched is still as they left it. When it is not, someone has
 * worked on it since, and taking the changes back would take their work too.
 */
export function untouched(now: AppConfig, changes: ConfigChange[]): boolean {
  const mine = new Set(changes.filter((c) => c.op !== 'delete').map((c) => c.resourceId));
  return changes.every((c) => {
    const found = find(now, c.resourceType, c.resourceId);
    if (c.op === 'delete') return found === null;
    if (!found) return false;
    if (c.resourceType !== 'table') return same(found.value, c.after);
    const { fields, indexes, ...rest } = found.value as unknown as TableDef;
    const { fieldOrder, ...after } = c.after as Json & { fieldOrder?: string[] };
    if (!same(rest, after)) return false;
    // A table I made goes with all it holds: only if all of that is mine as well.
    if (c.op === 'create') {
      return [...fields, ...indexes].every((x) => mine.has(x.id))
        && now.relationships.every((r) => (r.sourceTableId !== c.resourceId && r.targetTableId !== c.resourceId) || mine.has(r.id))
        && now.views.every((v) => v.tableId !== c.resourceId || mine.has(v.id));
    }
    return same(fields.map((f) => f.id).sort(byText), [...(fieldOrder ?? [])].sort(byText));
  });
}

/**
 * Whether what `operations` would replace is still what it was in `then`, when their form was
 * opened. Live updates move the draft on under an open form, so the draft's hash alone would let
 * the form put back what a colleague has just changed: access they closed, for one.
 */
export function stillAs(then: AppConfig, now: AppConfig, operations: ChangeOperation[]): boolean {
  return operations.filter((o) => o.op === 'update').every((o) => {
    const was = find(then, o.type, o.target)?.value;
    const is = find(now, o.type, o.target)?.value;
    return !!was && !!is && Object.keys(o.value as Json).every((key) => same(was[key], is[key]));
  });
}
