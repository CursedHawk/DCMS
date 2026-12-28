import { describe, expect, it } from 'vitest';
import type { AppConfig, RelationshipDef, TableDef } from '../../api';
import { functionsOf, type CodeFunction, type FunctionsApp } from '../../appFunctions';
import { isPublic, rulePaths } from '../access';
import { issuesOf, lines, stateOf, tableAt } from './graph';
import { arrange, heightOf, nameSize, NODE_WIDTH, place, type Box } from './layout';

const table = (id: string, fields = 3): TableDef => ({
  id, apiName: id, displayName: id, enabled: true, indexes: [],
  public: { read: 'none', create: false, updateOwn: false, deleteOwn: false },
  fields: Array.from({ length: fields }, (_, i) => ({ id: `${id}${i}`, apiName: `f${i}`, displayName: `F${i}`, type: 'text' })),
}) as unknown as TableDef;
const relate = (id: string, source: string, target: string, kind: RelationshipDef['kind'] = 'manyToOne') =>
  ({ id, apiName: id, kind, sourceTableId: source, targetTableId: target }) as RelationshipDef;
const config = (tables: TableDef[], relationships: RelationshipDef[] = []): AppConfig =>
  ({ schemaVersion: 1, settings: {}, tables, relationships, choiceSets: [], views: [], flows: [] });
const height = (t: TableDef) => heightOf(t, false);
const boxesOf = (c: AppConfig, at: Record<string, { x: number; y: number }>) =>
  new Map<string, Box>(c.tables.map((t) => [t.id, { ...at[t.id]!, width: NODE_WIDTH, height: height(t) }]));

function overlapping(boxes: Map<string, Box>): string[] {
  const all = [...boxes];
  return all.flatMap(([a, p], i) => all.slice(i + 1)
    .filter(([, q]) => p.x < q.x + q.width && q.x < p.x + p.width && p.y < q.y + q.height && q.y < p.y + p.height)
    .map(([b]) => `${a}/${b}`));
}

describe('where tables stand', () => {
  it('keeps every table apart, related to itself or to nothing included', () => {
    const c = config(['a', 'b', 'c', 'd', 'e'].map((id, i) => table(id, 3 + i * 5)), [
      relate('r1', 'a', 'b'), relate('r2', 'a', 'c'), relate('r3', 'b', 'c'), relate('r4', 'b', 'b'), relate('r5', 'a', 'b')]);
    expect(overlapping(boxesOf(c, arrange(c, height)))).toEqual([]);
  });

  it('leaves placed tables alone and gives a new one free space beside its relation', () => {
    const c = config([table('a'), table('b'), table('new'), table('alone')], [relate('r1', 'a', 'b'), relate('r2', 'new', 'a')]);
    const saved = { a: { x: 0, y: 0 }, b: { x: 360, y: 0 } };
    const at = place(c, saved, height);
    expect(at).toMatchObject(saved);
    expect(at.new!.x).toBe(360);
    expect(overlapping(boxesOf(c, at))).toEqual([]);
  });

  it('shows a dozen fields of a long table until it is expanded', () => {
    expect(heightOf(table('a', 28), false)).toBeLessThan(heightOf(table('a', 28), true));
    expect(heightOf(table('a', 12), false)).toBe(heightOf(table('a', 12), true));
  });
});

describe('relationship lines', () => {
  const c = config([table('a'), table('b')], [relate('one', 'a', 'b'), relate('two', 'a', 'b', 'manyToMany'), relate('self', 'a', 'a', 'oneToOne')]);
  const drawn = lines(c.relationships, boxesOf(c, { a: { x: 0, y: 0 }, b: { x: 500, y: 0 } }));

  it('leave from the facing sides, each from a point of its own', () => {
    expect(drawn.get('one')).toMatchObject({ source: { x: NODE_WIDTH, side: 'right', many: true }, target: { x: 500, side: 'left', many: false } });
    expect(drawn.get('two')!.target.many).toBe(true);
    expect(drawn.get('one')!.source.y).not.toBe(drawn.get('two')!.source.y);
    expect(drawn.get('one')!.target.y).not.toBe(drawn.get('two')!.target.y);
  });

  it('loop back when a table is related to itself', () => {
    const { source, target } = drawn.get('self')!;
    expect([source.side, target.side]).toEqual(['right', 'right']);
    expect(source.y).not.toBe(target.y);
  });

  it('are left out while one of their tables is missing', () => {
    expect(lines([relate('x', 'a', 'gone')], boxesOf(c, { a: { x: 0, y: 0 }, b: { x: 1, y: 1 } })).size).toBe(0);
  });
});

it('tells new and changed tables from live ones, and whose problem an issue is', () => {
  const a = table('a');
  expect(stateOf(a, null)).toBeNull();
  expect(stateOf(a, [])).toBe('new');
  expect(stateOf(a, [structuredClone(a)])).toBeNull();
  expect(stateOf(a, [table('a', 4)])).toBe('changed');
  const issue = (path: string) => ({ severity: 'error' as const, code: 'x', path, message: '' });
  expect(issuesOf(a, [issue('a'), issue('a.f1'), issue('ab.f1'), issue('choiceSets.a')]).map((i) => i.path)).toEqual(['a', 'a.f1']);
});

it('finds the table under a point, the upper one where two overlap', () => {
  const boxes = new Map([['low', { x: 0, y: 0, width: 100, height: 100 }], ['high', { x: 50, y: 50, width: 100, height: 100 }]]);
  expect(tableAt({ x: 60, y: 60 }, boxes)).toBe('high');
  expect(tableAt({ x: 10, y: 10 }, boxes)).toBe('low');
  expect(tableAt({ x: 300, y: 0 }, boxes)).toBeNull();
});

describe('what else a table shows', () => {
  const people = { ...table('people'), public: { read: 'none', create: false, updateOwn: false, deleteOwn: false, rules: [
    { path: ['account', 'territory'], field: 'f0', matches: 'user.groups', read: true, update: false, delete: false },
    { path: ['account', 'gone', 'territory'], field: 'f0', matches: 'user.id', read: true, update: false, delete: false },
  ] } } as TableDef;
  const c = config([people, table('accounts'), table('territories')], [
    relate('account', 'people', 'accounts'), relate('territory', 'accounts', 'territories'), relate('other', 'people', 'territories')]);

  it('lights up the way its row rules go, as far as it can be followed', () => {
    expect([...rulePaths(c, people)]).toEqual(['account', 'territory']);
    expect(isPublic(people)).toBe(true);
    expect(isPublic(table('x'))).toBe(false);
  });

  it('names the functions it starts before those that only use it', () => {
    const app = { slug: 'fn', name: 'Automations' } as FunctionsApp;
    const f = (name: string, triggers: Record<string, unknown>[], tables: string[] = []): CodeFunction =>
      ({ name, triggers, http: [], uses: { tables: Object.fromEntries(tables.map((x) => [x, ['read']])) } });
    const apps = [{ app, functions: [
      f('audit', [{ kind: 'http' }], ['crm.people', 'crm.accounts']),
      f('welcome', [{ kind: 'row', table: 'crm.people', event: 'created' }], ['crm.people']),
      f('linked', [{ kind: 'relation', relationship: 'crm.account', event: 'created' }]),
      // Another app's table of the same name.
      f('elsewhere', [{ kind: 'row', table: 'hr.people', event: 'created' }]),
    ] }];
    const names = (t: TableDef) => functionsOf(t, 'crm', c, apps).map((x) => `${x.name}${x.reacts ? '!' : ''}`);
    expect(names(people)).toEqual(['linked!', 'welcome!', 'audit']);
    expect(names(c.tables[1]!)).toEqual(['linked!', 'audit']);
    expect(names(c.tables[2]!)).toEqual([]);
  });
});

describe('arranging a model where everything refers to the same table', () => {
  const others = Array.from({ length: 80 }, (_, i) => table(`t${i}`));
  const c = config([table('employee'), ...others], others.map((o) => relate(`r${o.id}`, o.id, 'employee')));
  const at = Object.values(arrange(c, () => 200)).map((p) => ({ ...p, width: NODE_WIDTH, height: 200 }));

  it('gives it the shape of a screen, not one endless column', () => {
    const width = Math.max(...at.map((b) => b.x + b.width));
    const height = Math.max(...at.map((b) => b.y + b.height));
    expect(width / height).toBeGreaterThan(1);
    expect(width / height).toBeLessThan(2.2);
  });

  it('puts no table over another', () => {
    const hits = at.flatMap((a, i) => at.slice(i + 1).filter((b) => a.x < b.x + b.width && b.x < a.x + a.width && a.y < b.y + b.height && b.y < a.y + a.height));
    expect(hits).toEqual([]);
  });
});

describe('a table\'s name when far out', () => {
  it('is larger the shorter it is, and wraps where there is height for it', () => {
    expect(nameSize('Deal', 300)).toBeGreaterThan(nameSize('Qualification type', 300));
    expect(nameSize('Core employee', 300)).toBeGreaterThan(nameSize('Core employee', 80));
  });

  it('stays legible for one long word', () => {
    expect(nameSize('Averyveryverylongsinglewordname', 80)).toBe(20);
  });
});
