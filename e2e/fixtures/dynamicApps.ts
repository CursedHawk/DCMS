import type { Route } from '@playwright/test';
import type { MockApi } from './api';
import * as data from './data';

/** A Dynamic App called CRM in the console, and a server that really applies change sets to its draft. */

const MODEL = '/api/admin/plugins/crm/_model';

export const CRM_GRANTS = [
  ...data.ALL_TENANT_PERMISSIONS,
  ...['model-read', 'model-write', 'publish', 'data-read', 'data-write', 'data-delete', 'data-import'].map((p) => `plugin:dynamic-apps:crm:${p}`),
];

export const CRM_INSTANCE = {
  id: 'cccccccc-0000-0000-0000-0000000000d1', pluginId: 'dynamic-apps', slug: 'crm', name: 'CRM',
  description: 'Sales CRM', enabled: true, config: '{}', aiToolsEnabled: true,
};

export function installCrm(api: MockApi): void {
  api
    .on('GET', '/api/admin/plugin-ui', [
      ...data.PLUGIN_UI,
      {
        pluginId: 'dynamic-apps', name: 'Dynamic Apps', icon: 'DatabaseZap', source: 'builtin',
        module: { kind: 'builtin', key: 'Dcms.Plugins.DynamicApps' },
        screens: [
          { id: 'configuration', title: 'Configuration', titles: { cs: 'Konfigurace' }, description: null, scope: 'instance',
            icon: 'Blocks', permission: 'plugin:dynamic-apps:model-read', section: 'admin', allowed: true },
          { id: 'records', title: 'Records', titles: { cs: 'Záznamy' }, description: null, scope: 'instance',
            icon: 'Table', permission: 'plugin:dynamic-apps:data-read', section: 'work', allowed: true },
        ],
        instances: [{ id: CRM_INSTANCE.id, slug: 'crm', name: 'CRM', enabled: true }],
      },
    ])
    .on('GET', '/api/admin/plugins/instances', [...data.PLUGIN_INSTANCES, CRM_INSTANCE])
    .on('GET', '/api/admin/plugins/catalog', [
      ...data.PLUGIN_CATALOG,
      {
        id: 'dynamic-apps', name: 'Dynamic Apps', version: '1.0.0', description: 'Your own tables.', allowMultipleInstances: true,
        configJsonSchema: '{}', permissions: [], dependencies: [], publicConfigKeys: [], contentTypes: [], provides: [], consumes: [],
      },
    ])
    .on('GET', `${MODEL}/layout`, { positions: {} });
}

/** A Functions app beside it: one function a deal starts, one that reads companies. */
export function installFunctions(api: MockApi, overview: unknown = {
  live: 1, builds: [],
  functions: [
    { name: 'notify', description: 'Tells sales', triggers: [{ kind: 'row', table: 'crm.deals', event: 'created' }], http: [], uses: { tables: { 'crm.companies': ['read'] } } },
  ],
}): void {
  api
    .on('GET', '/api/admin/plugins/instances', [...data.PLUGIN_INSTANCES, CRM_INSTANCE, {
      id: 'cccccccc-0000-0000-0000-0000000000f1', pluginId: 'functions', slug: 'fn', name: 'Automations', description: '', enabled: true, config: '{}', aiToolsEnabled: true,
    }])
    .on('POST', '/api/admin/contracts/functions.code@1/Overview', overview);
}

type Item = Record<string, unknown> & { id: string; apiName: string };
type Table = Item & { fields: Item[]; indexes: Item[] };
interface Config {
  schemaVersion: number;
  settings: Record<string, unknown>;
  tables: Table[];
  relationships: Item[];
  choiceSets: Item[];
  views: Item[];
  flows: Item[];
}
interface Operation { op: string; type: string; target?: string; value?: Record<string, unknown> }

export const field = (id: string, apiName: string, displayName: string, type = 'text', more: object = {}): Item => ({
  id, apiName, displayName, type, required: false, unique: false, searchable: false, sortable: false, filterable: false,
  deprecated: false, readOnly: false, hiddenFromPublic: false, ...more,
});

/** What the server says of a table nobody has opened to the site. */
const CLOSED = { read: 'none', create: false, updateOwn: false, deleteOwn: false };

export const table = (id: string, apiName: string, displayName: string, fields: Item[]): Table => ({
  id, apiName, displayName, pluralName: `${displayName}s`, enabled: true, primaryFieldId: fields[0]?.id,
  public: CLOSED, fields, indexes: [],
});

/** What the server keeps of an app, and the rules a screen depends on: hashes, cascades, the change list. */
export class FakeModel {
  config: Config;
  positions: Record<string, { x: number; y: number }> = {};
  managed = false;
  private version = 1;
  private readonly live: Config;

  constructor(config: Partial<Config>) {
    this.live = { schemaVersion: 1, settings: {}, tables: [], relationships: [], choiceSets: [], views: [], flows: [], ...config };
    this.config = structuredClone(this.live);
  }

  install(api: MockApi): this {
    const revision = (number: number, status: string, hash: string) => ({
      id: `bbbbbbbb-0000-0000-0000-00000000000${number}`, number, status, source: 'human', hash,
      createdAt: '2026-10-07T10:00:00Z', updatedAt: '2026-10-07T10:00:00Z',
    });
    const draft = () => revision(2, 'draft', this.hash);
    const live = revision(1, 'published', 'hash-live');
    installCrm(api);
    api
      .on('GET', MODEL, () => ({ draft: draft(), published: live, hash: this.hash, managed: this.managed }))
      .on('GET', `${MODEL}/draft`, () => ({ revision: draft(), config: this.config }))
      .on('GET', `${MODEL}/published`, { revision: live, config: this.live })
      .on('GET', `${MODEL}/layout`, () => ({ positions: this.positions }))
      .on('PUT', `${MODEL}/layout`, ({ body }: { body: unknown }) => {
        this.positions = { ...this.positions, ...(body as { positions: FakeModel['positions'] }).positions };
        return { positions: this.positions };
      })
      .on('POST', `${MODEL}/draft/changes`, ({ route, body }: { route: Route; body: unknown }) => {
        const { expectedHash, operations } = body as { expectedHash: string; operations: Operation[] };
        if (expectedHash !== this.hash) {
          return route.fulfill({ status: 409, contentType: 'application/json', body: JSON.stringify({ error: 'changed' }) }).then(() => undefined);
        }
        const before = this.config;
        this.apply(operations);
        return { draft: draft(), changes: diff(before, this.config), issues: [] };
      });
    return this;
  }

  get hash(): string {
    return `hash-${this.version}`;
  }

  /** Also what a colleague does: the open screens hear of it from the hub. */
  apply(operations: Operation[]): void {
    const next = structuredClone(this.config);
    for (const operation of operations) applyOne(next, operation);
    this.config = next;
    this.version++;
  }
}

function applyOne(config: Config, { op, type, target, value = {} }: Operation): void {
  const owner = config.tables.find((t) => t.id === target);
  const lists: Record<string, Item[][]> = {
    table: [config.tables], relationship: [config.relationships], view: [config.views], choiceSet: [config.choiceSets],
    field: config.tables.map((t) => t.fields), index: config.tables.map((t) => t.indexes),
  };
  if (op === 'create') {
    const list = type === 'field' ? owner!.fields : type === 'index' ? owner!.indexes : lists[type]![0]!;
    const made = { ...value, id: (value.id as string) ?? crypto.randomUUID() } as Item;
    if (type === 'table') {
      const fields = ((made.fields as Item[]) ?? []).map((f) => ({ ...f, id: f.id ?? crypto.randomUUID() }));
      Object.assign(made, { public: CLOSED, ...made, fields, indexes: made.indexes ?? [], primaryFieldId: fields.find((f) => f.apiName === made.primaryFieldId)?.id ?? made.primaryFieldId });
    }
    list.push(made);
    return;
  }
  const list = lists[type]!.find((l) => l.some((x) => x.id === target));
  if (!list) throw new Error(`fake server: no ${type} ${target}`);
  const at = list.findIndex((x) => x.id === target);
  if (op === 'delete') {
    list.splice(at, 1);
    if (type === 'table') {
      config.relationships = config.relationships.filter((r) => r.sourceTableId !== target && r.targetTableId !== target);
      config.views = config.views.filter((v) => v.tableId !== target);
    }
    return;
  }
  const { fieldOrder, ...patch } = value as { fieldOrder?: string[] };
  const next = merge(list[at]!, patch) as Item;
  if (fieldOrder) next.fields = fieldOrder.map((id) => (next.fields as Item[]).find((f) => f.id === id)!);
  list[at] = next;
}

/** A JSON merge patch, as the server applies it: null removes, objects merge, the rest replaces. */
function merge(was: Record<string, unknown>, patch: Record<string, unknown>): Record<string, unknown> {
  const isObject = (x: unknown): x is Record<string, unknown> => typeof x === 'object' && x !== null && !Array.isArray(x);
  const next = { ...was };
  for (const [key, value] of Object.entries(patch)) {
    if (value === null) delete next[key];
    else next[key] = isObject(value) ? merge(isObject(next[key]) ? next[key] : {}, value) : value;
  }
  return next;
}

function diff(before: Config, after: Config) {
  const flat = (config: Config) => {
    const out = new Map<string, { type: string; path: string; value: Record<string, unknown> }>();
    const name = (id: unknown) => config.tables.find((t) => t.id === id)?.apiName;
    for (const c of config.choiceSets) out.set(c.id, { type: 'choiceSet', path: c.apiName, value: c });
    for (const { fields, indexes, ...rest } of config.tables) {
      out.set(rest.id, { type: 'table', path: rest.apiName, value: { ...rest, fieldOrder: fields.map((f) => f.id) } });
      for (const f of fields) out.set(f.id, { type: 'field', path: `${rest.apiName}.${f.apiName}`, value: f });
      for (const i of indexes) out.set(i.id, { type: 'index', path: `${rest.apiName}.${i.apiName}`, value: i });
    }
    for (const r of config.relationships) out.set(r.id, { type: 'relationship', path: `${name(r.sourceTableId)}.${r.apiName}`, value: r });
    for (const v of config.views) out.set(v.id, { type: 'view', path: `${name(v.tableId)}.${v.apiName}`, value: v });
    return out;
  };
  const a = flat(before);
  const b = flat(after);
  // Adding or removing a field is that field's change, not its table's.
  const comparable = (value: Record<string, unknown>, other: Record<string, unknown>) =>
    JSON.stringify({ ...value, fieldOrder: (value.fieldOrder as string[] | undefined)?.filter((id) => (other.fieldOrder as string[]).includes(id)) });
  const changes: object[] = [];
  for (const [id, { type, path, value }] of a) {
    const now = b.get(id);
    if (!now) changes.push({ op: 'delete', resourceType: type, resourceId: id, path, before: value, destructive: true });
    else if (comparable(value, now.value) !== comparable(now.value, value)) {
      changes.push({ op: 'update', resourceType: type, resourceId: id, path: now.path, before: value, after: now.value, destructive: false });
    }
  }
  for (const [id, { type, path, value }] of b) {
    if (!a.has(id)) changes.push({ op: 'create', resourceType: type, resourceId: id, path, after: value, destructive: false });
  }
  return changes;
}
