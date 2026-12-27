import { test, expect } from '../fixtures/test';
import * as data from '../fixtures/data';
import { pointerDrag } from '../fixtures/dnd';

/**
 * The Dynamic Apps screens (docs/adr/0021) in the real console against a mocked server: the
 * configuration screen edits the draft through change sets that name the hash they were made
 * against, says so when someone else got there first, and publishes only after a review; the
 * records screen edits a record with its version.
 */

test.use({
  grants: [
    ...data.ALL_TENANT_PERMISSIONS,
    'plugin:dynamic-apps:crm:model-read',
    'plugin:dynamic-apps:crm:model-write',
    'plugin:dynamic-apps:crm:publish',
    'plugin:dynamic-apps:crm:data-read',
    'plugin:dynamic-apps:crm:data-write',
    'plugin:dynamic-apps:crm:data-delete',
    'plugin:dynamic-apps:crm:data-import',
  ],
});

const INSTANCE = {
  id: 'cccccccc-0000-0000-0000-0000000000d1', pluginId: 'dynamic-apps', slug: 'crm', name: 'CRM',
  description: 'Sales CRM', enabled: true, config: '{}', aiToolsEnabled: true,
};

const TABLE_ID = 'aaaaaaaa-0000-0000-0000-000000000001';
const TITLE_ID = 'aaaaaaaa-0000-0000-0000-000000000002';
const AMOUNT_ID = 'aaaaaaaa-0000-0000-0000-000000000003';
const STAGE_ID = 'aaaaaaaa-0000-0000-0000-000000000004';
const STAGES_ID = 'aaaaaaaa-0000-0000-0000-000000000005';

const DEALS = {
  id: TABLE_ID, apiName: 'deals', displayName: 'Deal', pluralName: 'Deals', enabled: true, primaryFieldId: TITLE_ID,
  public: { read: 'none', create: false, updateOwn: false, deleteOwn: false },
  fields: [
    { id: TITLE_ID, apiName: 'title', displayName: 'Title', type: 'text', required: true, unique: false, searchable: true, sortable: true,
      filterable: false, deprecated: false, readOnly: false, hiddenFromPublic: false },
    { id: AMOUNT_ID, apiName: 'amount', displayName: 'Amount', type: 'decimal', required: false, unique: false, searchable: false,
      sortable: true, filterable: false, deprecated: false, readOnly: false, hiddenFromPublic: false },
    { id: STAGE_ID, apiName: 'stage', displayName: 'Stage', type: 'choice', choiceSetId: STAGES_ID, required: false, unique: false,
      searchable: false, sortable: false, filterable: true, deprecated: false, readOnly: false, hiddenFromPublic: false },
  ],
  indexes: [],
};

const STAGES = { id: STAGES_ID, apiName: 'deal_stage', displayName: 'Stage',
  options: [{ value: 'lead', label: 'Lead' }, { value: 'won', label: 'Won' }, { value: 'lost', label: 'Lost' }] };

const CONFIG = { schemaVersion: 1, settings: {}, tables: [DEALS], relationships: [], choiceSets: [STAGES], views: [], flows: [] };

const revision = (number: number, status: string, hash: string) => ({
  id: `bbbbbbbb-0000-0000-0000-00000000000${number}`, number, status, source: 'human', hash,
  createdAt: '2026-10-07T10:00:00Z', updatedAt: '2026-10-07T10:00:00Z',
});

const DRAFT = revision(2, 'draft', 'hash-draft');
const LIVE = { ...revision(1, 'published', 'hash-live'), publishedAt: '2026-10-06T10:00:00Z' };

test.beforeEach(async ({ api }) => {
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
        instances: [{ id: INSTANCE.id, slug: 'crm', name: 'CRM', enabled: true }],
      },
    ])
    .on('GET', '/api/admin/plugins/instances', [...data.PLUGIN_INSTANCES, INSTANCE])
    .on('GET', '/api/admin/plugins/catalog', [
      ...data.PLUGIN_CATALOG,
      {
        id: 'dynamic-apps', name: 'Dynamic Apps', version: '1.0.0', description: 'Your own tables.', allowMultipleInstances: true,
        configJsonSchema: '{}', permissions: [], dependencies: [], publicConfigKeys: [], contentTypes: [], provides: [], consumes: [],
      },
    ])
    .on('GET', '/api/admin/plugins/crm/_model', { draft: DRAFT, published: LIVE, hash: DRAFT.hash })
    .on('GET', '/api/admin/plugins/crm/_model/draft', { revision: DRAFT, config: CONFIG })
    .on('GET', '/api/admin/plugins/crm/_model/published', { revision: LIVE, config: CONFIG })
    .on('GET', '/api/admin/plugins/crm/_model/records', { revision: LIVE, config: CONFIG })
    .on('GET', '/api/admin/plugins/crm/_model/revisions', { items: [DRAFT, LIVE], total: 2 })
    .on('GET', '/api/admin/plugins/crm/_model/draft/preview', {
      draft: DRAFT, published: LIVE, canPublish: true, hasDestructiveChanges: true, issues: [],
      changes: [
        { op: 'create', resourceType: 'field', path: 'deals.stage', destructive: false },
        { op: 'delete', resourceType: 'field', path: 'deals.legacy', destructive: true },
      ],
    })
    .on('POST', '/api/admin/plugins/crm/_model/draft/publish', { published: true, revision: { ...DRAFT, status: 'published' }, issues: [] });
});

test('a field is added to the draft as a change set naming the hash it was made against', async ({ page, api }) => {
  api.on('POST', '/api/admin/plugins/crm/_model/draft/changes', { draft: DRAFT, changes: [], issues: [] });
  await page.goto('/apps/crm/configuration');

  await expect(page.getByRole('navigation', { name: 'CRM' }).getByRole('link', { name: 'Configuration' })).toHaveAttribute('aria-current', 'page');
  await expect(page.getByText('Draft r2')).toBeVisible();
  await expect(page.getByRole('table').getByText('Amount', { exact: true })).toBeVisible();

  await page.getByRole('button', { name: 'Add field' }).click();
  await page.getByLabel('Name', { exact: true }).fill('Close date');
  await expect(page.getByLabel('API name')).toHaveValue('close_date');
  await page.getByRole('button', { name: 'Save' }).click();

  await expect.poll(() => api.requestsTo('POST', '/api/admin/plugins/crm/_model/draft/changes').length).toBe(1);
  const body = api.requestsTo('POST', '/api/admin/plugins/crm/_model/draft/changes')[0]!.body as {
    expectedHash: string;
    operations: { op: string; type: string; target: string; value: { apiName: string } }[];
  };
  expect(body.expectedHash).toBe('hash-draft');
  expect(body.operations[0]).toMatchObject({ op: 'create', type: 'field', target: TABLE_ID, value: { apiName: 'close_date' } });
});

test('a stale draft is reported and reloaded rather than overwritten', async ({ page, api }) => {
  api.on('POST', '/api/admin/plugins/crm/_model/draft/changes', ({ route }: { route: import('@playwright/test').Route }) =>
    route.fulfill({ status: 409, contentType: 'application/json', body: JSON.stringify({ error: 'changed' }) }).then(() => undefined));
  await page.goto('/apps/crm/configuration');
  const loads = api.requestsTo('GET', '/api/admin/plugins/crm/_model').length;

  await page.getByRole('button', { name: 'Add field' }).click();
  await page.getByLabel('Name', { exact: true }).fill('Stage');
  await page.getByRole('button', { name: 'Save' }).click();

  await expect(page.getByText(/changed elsewhere/)).toBeVisible();
  await expect.poll(() => api.requestsTo('GET', '/api/admin/plugins/crm/_model').length).toBeGreaterThan(loads);
});

test('publishing goes through a review that flags destructive changes', async ({ page, api }) => {
  await page.goto('/apps/crm/configuration');

  await page.getByRole('button', { name: 'Review & publish' }).click();
  const review = page.getByRole('dialog');
  await expect(review.getByText('deals.legacy')).toBeVisible();
  await expect(review.getByText(/may lose or reject existing data/)).toBeVisible();
  await review.getByRole('button', { name: 'Publish' }).click();

  await expect.poll(() => api.requestsTo('POST', '/api/admin/plugins/crm/_model/draft/publish').length).toBe(1);
  expect(api.requestsTo('POST', '/api/admin/plugins/crm/_model/draft/publish')[0]!.body).toEqual({ expectedHash: 'hash-draft' });
});

test('a record is edited with the version it was read at', async ({ page, api }) => {
  const record = { id: 'dddddddd-0000-0000-0000-000000000001', version: 3, created_at: '2026-10-07T10:00:00Z', updated_at: '2026-10-07T10:00:00Z',
    title: 'Big one', amount: 25000 };
  api
    .on('POST', '/api/admin/plugins/crm/_records/deals/query', { items: [record], total: 1, page: 1, pageSize: 25 })
    .on('PATCH', '/api/admin/plugins/crm/_records/deals/:id', { ...record, version: 4, title: 'Bigger one' });
  await page.goto('/apps/crm/records');

  await page.getByRole('table').getByText('Big one').click();
  await page.getByRole('dialog').getByLabel('Title').fill('Bigger one');
  await page.getByRole('button', { name: 'Save' }).click();

  await expect.poll(() => api.requestsTo('PATCH', `/api/admin/plugins/crm/_records/deals/${record.id}`).length).toBe(1);
  expect(api.requestsTo('PATCH', `/api/admin/plugins/crm/_records/deals/${record.id}`)[0]!.body).toEqual({ title: 'Bigger one', version: 3 });
});

test('Ask AI opens the assistant on this app, and the conversation can move to the full page', async ({ page }) => {
  await page.goto('/apps/crm/configuration');

  await page.getByRole('button', { name: 'Ask AI' }).click();
  const dock = page.getByRole('dialog', { name: 'Assistant' });
  await expect(dock.getByText(/the CRM app's configuration \(Dynamic Apps instance "crm"\), model tab; draft revision 2 is open/)).toBeVisible();

  await dock.getByRole('button', { name: 'Open in full view' }).click();
  await expect(page).toHaveURL(/\/assistant$/);
});

test('Ask AI on an app whose AI tools are off offers to turn them on first', async ({ page, api }) => {
  api
    .on('GET', '/api/admin/plugin-ui', [
      ...data.PLUGIN_UI,
      {
        pluginId: 'dynamic-apps', name: 'Dynamic Apps', icon: 'DatabaseZap', source: 'builtin',
        module: { kind: 'builtin', key: 'Dcms.Plugins.DynamicApps' },
        screens: [{ id: 'configuration', title: 'Configuration', titles: {}, description: null, scope: 'instance',
          icon: 'Blocks', permission: 'plugin:dynamic-apps:model-read', nav: null, allowed: true }],
        instances: [{ id: INSTANCE.id, slug: 'crm', name: 'CRM', enabled: true, aiToolsEnabled: false }],
      },
    ])
    .on('GET', '/api/admin/plugins/instances', [...data.PLUGIN_INSTANCES, { ...INSTANCE, aiToolsEnabled: false }])
    .on('PUT', `/api/admin/plugins/instances/${INSTANCE.id}`, ({ route }: { route: import('@playwright/test').Route }) =>
      route.fulfill({ status: 204 }).then(() => undefined));
  await page.goto('/apps/crm/configuration');

  await page.getByRole('button', { name: 'Ask AI' }).click();
  const offer = page.getByRole('dialog', { name: 'Let the assistant work on this app?' });
  await offer.getByRole('button', { name: 'Turn on and ask' }).click();

  await expect.poll(() => api.requestsTo('PUT', `/api/admin/plugins/instances/${INSTANCE.id}`).length).toBe(1);
  expect(api.requestsTo('PUT', `/api/admin/plugins/instances/${INSTANCE.id}`)[0]!.body).toEqual({ aiToolsEnabled: true });
  await expect(page.getByRole('dialog', { name: 'Assistant' })).toBeVisible();
});

test('a publish the server refuses says why', async ({ page, api }) => {
  api.on('POST', '/api/admin/plugins/crm/_model/draft/publish', ({ route }: { route: import('@playwright/test').Route }) =>
    route.fulfill({
      status: 422,
      contentType: 'application/json',
      body: JSON.stringify({
        published: false, revision: DRAFT,
        issues: [{ severity: 'error', code: 'required-without-data', path: 'activities.type',
          message: '1 existing record(s) have no value for it. Give it a default, fill it in first, or leave it optional.' }],
      }),
    }).then(() => undefined));
  await page.goto('/apps/crm/configuration');

  await page.getByRole('button', { name: 'Review & publish' }).click();
  const review = page.getByRole('dialog');
  await review.getByRole('button', { name: 'Publish' }).click();

  await expect(review.getByText(/1 existing record\(s\) have no value/)).toBeVisible();
  await expect(review.getByText('activities.type')).toBeVisible();
  await expect(review.getByRole('button', { name: 'Publish' })).toBeDisabled();

  // The assistant is offered the issues to fix, as a question the member sends or not.
  await review.getByRole('button', { name: 'Ask AI' }).click();
  const dock = page.getByRole('dialog', { name: 'Assistant' });
  await expect(dock.getByRole('textbox')).toHaveValue(/^Publishing the draft is blocked by these issues\..*\n- activities\.type: 1 existing record\(s\) have no value/s);
});

test("a record's choice is changed right in the list, and the list is filtered by picked choices", async ({ page, api }) => {
  const record = { id: 'dddddddd-0000-0000-0000-000000000002', version: 5, created_at: '2026-10-07T10:00:00Z', updated_at: '2026-10-07T10:00:00Z',
    title: 'Pending', amount: 100, stage: 'lead' };
  api
    .on('POST', '/api/admin/plugins/crm/_records/deals/query', { items: [record], total: 1, page: 1, pageSize: 25 })
    .on('PATCH', '/api/admin/plugins/crm/_records/deals/:id', { ...record, version: 6, stage: 'won' });
  await page.goto('/apps/crm/records');

  const table = page.getByRole('table');
  await table.getByRole('combobox', { name: 'Change Stage' }).click();
  await page.getByRole('option', { name: 'Won' }).click();
  await expect.poll(() => api.requestsTo('PATCH', `/api/admin/plugins/crm/_records/deals/${record.id}`).length).toBe(1);
  expect(api.requestsTo('PATCH', `/api/admin/plugins/crm/_records/deals/${record.id}`)[0]!.body).toEqual({ stage: 'won', version: 5 });
  await expect(page.getByRole('dialog')).toHaveCount(0);

  await page.getByRole('button', { name: 'Filter by Stage' }).click();
  await page.getByRole('menuitemcheckbox', { name: 'Won' }).click();
  await page.getByRole('menuitemcheckbox', { name: 'Lost' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/plugins/crm/_records/deals/query')
    .some((r) => JSON.stringify((r.body as { filter?: unknown }).filter) === JSON.stringify({ field: 'stage', op: 'in', value: ['won', 'lost'] })))
    .toBe(true);
});

test('a row access rule is saved as part of the table public access', async ({ page, api }) => {
  api
    .on('GET', '/api/admin/plugins/crm/_model/public', { revision: 1, tables: [] })
    .on('POST', '/api/admin/plugins/crm/_model/draft/changes', { draft: DRAFT, changes: [], issues: [] });
  await page.goto('/apps/crm/configuration');
  await page.getByRole('tab', { name: 'Public access & API' }).click();

  await page.getByRole('button', { name: 'Add rule' }).click();
  await page.getByLabel('Field of deals').click();
  await page.getByRole('option', { name: 'title' }).click();
  await page.getByLabel('change', { exact: true }).last().click();
  await page.getByRole('button', { name: 'Save' }).click();

  await expect.poll(() => api.requestsTo('POST', '/api/admin/plugins/crm/_model/draft/changes').length).toBe(1);
  const body = api.requestsTo('POST', '/api/admin/plugins/crm/_model/draft/changes')[0]!.body as {
    operations: { op: string; type: string; target: string; value: { public: { rules: unknown[] } } }[];
  };
  expect(body.operations[0]).toMatchObject({ op: 'update', type: 'table', target: TABLE_ID });
  expect(body.operations[0]!.value.public.rules).toEqual([
    { path: [], field: 'title', matches: 'user.email', read: true, update: true, delete: false },
  ]);
});

test('a CSV file is checked, then imported into the table', async ({ page, api }) => {
  const IMPORT = '/api/admin/plugins/crm/_records/deals/import';
  api
    .on('POST', '/api/admin/plugins/crm/_records/deals/query', { items: [], total: 0, page: 1, pageSize: 25 })
    .on('POST', IMPORT, ({ query }: { query: URLSearchParams }) =>
      query.get('dryRun') === 'true'
        ? { rows: 2, created: 0, dryRun: true, errors: [], errorCount: 0 }
        : { rows: 2, created: 2, dryRun: false, errors: [], errorCount: 0 });
  await page.goto('/apps/crm/records');

  await page.getByRole('button', { name: 'Import CSV' }).click();
  await page.getByLabel('CSV file').setInputFiles({ name: 'deals.csv', mimeType: 'text/csv', buffer: Buffer.from('title,amount\nBig one,100\nSmall one,5\n') });
  await page.getByRole('button', { name: 'Check' }).click();
  await expect(page.getByText('All 2 rows are ready to import.')).toBeVisible();
  await page.getByRole('button', { name: 'Import 2 records' }).click();

  await expect.poll(() => api.requestsTo('POST', IMPORT).length).toBe(2);
  const [check, run] = api.requestsTo('POST', IMPORT);
  expect(check!.query.get('dryRun')).toBe('true');
  expect(run!.query.get('dryRun')).toBe('false');
  expect(run!.body).toEqual({ csv: 'title,amount\nBig one,100\nSmall one,5\n' });
});

test.describe('a member who may read the app\'s records and nothing else', () => {
  test.use({ grants: ['plugin:dynamic-apps:crm:data-read'] });

  test('opens them from the menu, without the plugin management around them', async ({ page, api }) => {
    const record = { id: 'dddddddd-0000-0000-0000-000000000002', version: 1, created_at: '2026-10-07T10:00:00Z',
      updated_at: '2026-10-07T10:00:00Z', title: 'Small one', amount: 10 };
    api
      .on('GET', '/api/admin/navigation', {
        items: [
          { to: '/', labelKey: 'nav.dashboard', icon: 'LayoutDashboard', group: 'overview', label: null },
          {
            to: '/apps/crm', labelKey: null, icon: 'DatabaseZap', group: 'apps', label: 'CRM', detail: 'Dynamic Apps',
            children: [{ to: '/apps/crm/records', label: 'Records' }],
          },
          { to: '/settings', labelKey: 'nav.settings', icon: 'Settings', group: 'workspace', label: null },
        ],
      })
      // What the server says this member may open: the records, not the configuration.
      .on('GET', '/api/admin/plugin-ui', [
        {
          pluginId: 'dynamic-apps', name: 'Dynamic Apps', icon: 'DatabaseZap', source: 'builtin',
          module: { kind: 'builtin', key: 'Dcms.Plugins.DynamicApps' },
          screens: [
            { id: 'configuration', title: 'Configuration', titles: null, description: null, scope: 'instance',
              icon: 'Blocks', permission: 'plugin:dynamic-apps:model-read', section: 'admin', allowed: false },
            { id: 'records', title: 'Records', titles: null, description: null, scope: 'instance',
              icon: 'Table', permission: 'plugin:dynamic-apps:data-read', section: 'work', allowed: true },
          ],
          instances: [{ id: INSTANCE.id, slug: 'crm', name: 'CRM', enabled: true }],
        },
      ])
      .on('POST', '/api/admin/plugins/crm/_records/deals/query', { items: [record], total: 1, page: 1, pageSize: 25 });
    await page.goto('/');

    await page.getByRole('navigation', { name: 'Sections' }).getByRole('link', { name: 'CRM' }).click();

    await expect(page).toHaveURL(/\/apps\/crm\/records$/);
    await expect(page.getByRole('heading', { name: 'CRM', level: 1 })).toBeVisible();
    await expect(page.getByRole('table').getByText('Small one')).toBeVisible();
    // The same app as anyone's, with only what this member may open: no Admin group at all.
    const app = page.getByRole('navigation', { name: 'CRM' });
    await expect(app.getByRole('link')).toHaveText(['Records']);
    await expect(page.getByRole('switch', { name: 'Plugin enabled' })).toHaveCount(0);
    expect(api.requestsTo('GET', '/api/admin/plugins/crm/_model/published')).toHaveLength(0);
  });
});

test("the maker's default view opens the table, and a member filters and saves a view of their own", async ({ page, api }) => {
  const BIG = { id: 'aaaaaaaa-0000-0000-0000-0000000000a1', apiName: 'big', displayName: 'Big deals', tableId: TABLE_ID,
    columns: [TITLE_ID, AMOUNT_ID], sort: [{ fieldId: AMOUNT_ID, descending: true }], isDefault: true };
  api
    .on('GET', '/api/admin/plugins/crm/_model/records', { revision: LIVE, config: { ...CONFIG, views: [BIG] } })
    .on('POST', '/api/admin/plugins/crm/_records/deals/query', {
      items: [{ id: 'dddddddd-0000-0000-0000-000000000009', version: 1, created_at: '2026-10-07T10:00:00Z', updated_at: '2026-10-07T10:00:00Z', title: 'Huge', amount: 9000, stage: 'won' }],
      total: 1, page: 1, pageSize: 25,
    })
    .on('POST', '/api/admin/views', ({ body }) => ({ id: 'v9', mine: true, ...(body as object) }));
  await page.goto('/apps/crm/records');

  // Built in, read-only here, and the table opens with it: its columns and its order.
  await expect(page.getByRole('button', { name: 'View: Big deals' })).toBeVisible();
  await expect(page.getByRole('columnheader', { name: /Amount/ })).toBeVisible();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/plugins/crm/_records/deals/query')
    .some((r) => JSON.stringify((r.body as { sort?: unknown }).sort) === JSON.stringify([{ field: 'amount', direction: 'desc' }])))
    .toBe(true);

  // Only what the table may filter on is offered: Stage is filterable, Title is not.
  await page.getByRole('button', { name: 'Filters' }).click();
  await page.getByRole('button', { name: 'Add condition' }).click();
  await page.getByRole('combobox', { name: 'Field' }).click();
  await expect(page.getByRole('option', { name: 'Title' })).toHaveCount(0);
  await page.getByRole('option', { name: 'Stage' }).click();
  await page.getByRole('checkbox', { name: 'Won' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/plugins/crm/_records/deals/query')
    .some((r) => JSON.stringify((r.body as { filter?: unknown }).filter) === JSON.stringify({ and: [{ field: 'stage', op: 'in', value: ['won'] }] })))
    .toBe(true);

  await page.getByRole('button', { name: 'Save as…' }).click();
  await page.getByLabel('Name').fill('Won big deals');
  await page.getByRole('dialog').getByRole('button', { name: 'Save' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/views').length).toBe(1);
  expect(api.requestsTo('POST', '/api/admin/views')[0]!.body).toMatchObject({
    table: 'apps:crm:deals',
    definition: { columns: ['title', 'amount'], sort: [{ field: 'amount', direction: 'desc' }], filter: { and: [{ field: 'stage', op: 'in', value: ['won'] }] } },
  });
});

const CHANGES = '/api/admin/plugins/crm/_model/draft/changes';

test('fields and choice options are put in order by dragging or with the arrows', async ({ page, api }) => {
  api
    .on('POST', CHANGES, { draft: DRAFT, changes: [], issues: [] })
    .on('GET', '/api/admin/plugins/crm/_model/draft', {
      revision: DRAFT,
      config: { ...CONFIG, choiceSets: [{ ...STAGES, options: [{ value: 'lead', label: 'Lead', color: '#888888' }, ...STAGES.options.slice(1)] }] },
    });
  await page.goto('/apps/crm/configuration');

  const sent = () => api.requestsTo('POST', CHANGES).map((r) => (r.body as { operations: unknown[] }).operations[0]);
  const order = (ids: string[]) => ({ op: 'update', type: 'table', target: TABLE_ID, value: { fieldOrder: ids } });
  const rows = page.getByRole('table').getByRole('row');
  await pointerDrag(rows.filter({ hasText: 'Stage' }).getByRole('button', { name: /^Reorder|^Drag/ }), rows.filter({ hasText: 'Title' }));
  await expect.poll(sent).toEqual([order([STAGE_ID, TITLE_ID, AMOUNT_ID])]);
  await page.getByRole('table').getByRole('button', { name: 'Move Amount up' }).click();
  await expect.poll(sent).toEqual([order([STAGE_ID, TITLE_ID, AMOUNT_ID]), order([AMOUNT_ID, TITLE_ID, STAGE_ID])]);

  // The option keeps the colour it had: only the order is new.
  await page.getByText('Stage (deal_stage)').locator('xpath=ancestor::*[.//button][1]').getByRole('button', { name: 'Edit' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('button', { name: 'Move Lead down' }).click();
  await expect(dialog.getByLabel('Value of option 1')).toHaveValue('won');
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect.poll(() => sent()[2]).toMatchObject({
    op: 'update', type: 'choiceSet', target: STAGES_ID,
    value: { options: [{ value: 'won', label: 'Won' }, { value: 'lead', label: 'Lead', color: '#888888' }, { value: 'lost', label: 'Lost' }] },
  });
});

/** The records query as the server answers a board: each column asks for its own. */
const columnsOf = (rows: { stage?: string }[]) => ({ body }: { body: unknown }) => {
  const find = (f: unknown): { op: string; value: unknown } | undefined => {
    const node = f as { field?: string; op: string; value: unknown; and?: unknown[] } | undefined;
    return node?.field === 'stage' ? node : node?.and?.map(find).find(Boolean);
  };
  const column = find((body as { filter?: unknown }).filter);
  const items = rows.filter((r) => (!column ? true : column.op === 'eq' ? r.stage === column.value : !r.stage));
  return { items, total: items.length, page: 1, pageSize: 25 };
};

test('records are a board by a choice field, and a card dropped in a column takes its value', async ({ page, api }) => {
  const record = (n: number, title: string, stage?: string) => ({
    id: `dddddddd-0000-0000-0000-00000000001${n}`, version: n, created_at: '2026-10-07T10:00:00Z', updated_at: '2026-10-07T10:00:00Z', title, amount: n * 100, stage,
  });
  const rows = [record(1, 'Acme'), record(2, 'Globex', 'lead'), record(3, 'Initech', 'lead')];
  const patch = (n: number) => `/api/admin/plugins/crm/_records/deals/${rows[n]!.id}`;
  api
    .on('POST', '/api/admin/plugins/crm/_records/deals/query', columnsOf(rows))
    .on('PATCH', '/api/admin/plugins/crm/_records/deals/:id', ({ body, params }: { body: unknown; params: Record<string, string> }) =>
      Object.assign(rows.find((r) => r.id === params.id)!, body as object))
    .on('POST', '/api/admin/views', { id: 'eeeeeeee-0000-0000-0000-000000000001', name: 'Pipeline', mine: true, definition: { columns: [], sort: [], board: 'stage' } });
  await page.goto('/apps/crm/records');

  await page.getByLabel('Show as').click();
  await page.getByRole('option', { name: 'Board by Stage' }).click();
  const column = (name: string) => page.getByRole('region', { name, exact: true });
  await expect(column('Lead').getByRole('listitem')).toHaveCount(2);
  await expect(column('No value').getByRole('listitem').filter({ hasText: 'Acme' })).toContainText('Amount:100');

  await pointerDrag(column('Lead').getByText('Globex'), column('Won'));
  await expect(column('Won').getByText('Globex')).toBeVisible();
  await expect.poll(() => api.requestsTo('PATCH', patch(1)).map((r) => r.body)).toEqual([{ stage: 'won', version: 2 }]);
  await expect(page.getByText('Moved to Won.')).toBeVisible();

  // Without dragging, and out of every column.
  await column('Lead').getByRole('button', { name: 'Move Initech to…' }).click();
  await page.getByRole('menuitem', { name: 'No value' }).click();
  await expect(column('No value').getByText('Initech')).toBeVisible();
  await expect.poll(() => api.requestsTo('PATCH', patch(2)).map((r) => r.body)).toEqual([{ stage: null, version: 3 }]);

  // Saved as a view, it is a board again for whoever opens it.
  await page.getByRole('button', { name: 'Save as…' }).click();
  await page.getByRole('dialog').getByLabel('Name').fill('Pipeline');
  await page.getByRole('dialog').getByRole('button', { name: 'Save' }).click();
  await expect.poll(() => (api.requestsTo('POST', '/api/admin/views')[0]?.body as { definition: { board: string } })?.definition.board).toBe('stage');
});

test("the maker's board is what a table opens with, and a refused move goes back", async ({ page, api }) => {
  const row = { id: 'dddddddd-0000-0000-0000-000000000021', version: 1, created_at: '2026-10-07T10:00:00Z', updated_at: '2026-10-07T10:00:00Z', title: 'Hooli', stage: 'lead' };
  const view = { id: 'eeeeeeee-0000-0000-0000-000000000002', apiName: 'pipeline', displayName: 'Pipeline', tableId: TABLE_ID,
    columns: [TITLE_ID], sort: [], boardFieldId: STAGE_ID, isDefault: true };
  api
    .on('GET', '/api/admin/plugins/crm/_model/records', { revision: LIVE, config: { ...CONFIG, views: [view] } })
    .on('POST', '/api/admin/plugins/crm/_records/deals/query', columnsOf([row]))
    .on('PATCH', '/api/admin/plugins/crm/_records/deals/:id', ({ route }: { route: import('@playwright/test').Route }) =>
      route.fulfill({ status: 409, contentType: 'application/json', body: JSON.stringify({ error: 'changed' }) }).then(() => undefined));
  await page.goto('/apps/crm/records');

  const column = (name: string) => page.getByRole('region', { name, exact: true });
  // "No value" starts out of sight: held at the board's edge, the card brings it in.
  await expect(column('Lead').getByText('Hooli')).toBeVisible();
  await expect(column('No value')).not.toBeInViewport();
  const board = (await page.getByRole('group', { name: 'Board by Stage' }).boundingBox())!;
  await pointerDrag(column('Lead').getByText('Hooli'), column('Won'), { drop: false });
  await page.mouse.move(board.x + board.width - 4, board.y + 60, { steps: 8 });
  await expect(column('No value')).toBeInViewport({ ratio: 0.8 });
  const target = (await column('No value').boundingBox())!;
  await page.mouse.move(target.x + 60, target.y + 60, { steps: 8 });
  await page.waitForTimeout(150);
  await page.mouse.up();
  await expect.poll(() => api.requestsTo('PATCH', `/api/admin/plugins/crm/_records/deals/${row.id}`).map((r) => r.body)).toEqual([{ stage: null, version: 1 }]);
  await expect(page.getByText(/was changed meanwhile/)).toBeVisible();
  await expect(column('Lead').getByText('Hooli')).toBeVisible();
  await expect(column('No value').getByText('Hooli')).toHaveCount(0);
});
