import AxeBuilder from '@axe-core/playwright';
import type { Locator, Page } from '@playwright/test';
import { test, expect } from '../fixtures/test';
import { pointerDrag, touchDrag } from '../fixtures/dnd';
import { CRM_GRANTS, FakeModel, field, installFunctions, table } from '../fixtures/dynamicApps';

/**
 * A Dynamic App's data model as a diagram (docs/adr/0050), against a server that applies the
 * change sets it is sent: what is built by dragging, what the keyboard does instead, undo, and
 * a colleague's changes arriving.
 */

// Wide enough that a small model opens with its fields drawn: narrower, tables show only their names.
test.use({ grants: CRM_GRANTS, viewport: { width: 1600, height: 900 } });

const [DEAL, COMPANY, PERSON] = ['aaaaaaaa-0000-0000-0000-000000000001', 'aaaaaaaa-0000-0000-0000-000000000002', 'aaaaaaaa-0000-0000-0000-000000000003'];
const STAGES = { id: 'aaaaaaaa-0000-0000-0000-000000000009', apiName: 'stage', displayName: 'Stage', options: [{ value: 'lead', label: 'Lead' }] };

const CHANGES = '/api/admin/plugins/crm/_model/draft/changes';
const LAYOUT = '/api/admin/plugins/crm/_model/layout';

const crm = () => new FakeModel({
  tables: [
    table(DEAL!, 'deals', 'Deal', [field('f1', 'title', 'Title', 'text', { required: true }), field('f2', 'amount', 'Amount', 'decimal')]),
    table(COMPANY!, 'companies', 'Company', [field('f3', 'name', 'Name')]),
    table(PERSON!, 'people', 'Person', [field('f4', 'email', 'Email', 'email')]),
  ],
  relationships: [{ id: 'r1', apiName: 'company', displayName: 'Company', kind: 'manyToOne', sourceTableId: DEAL, targetTableId: COMPANY, required: false, onDelete: 'setNull' }],
  choiceSets: [STAGES],
});

const node = (page: Page, name: string) => page.locator('.react-flow__node').filter({ has: page.getByText(name, { exact: true }).first() }).first();
const box = (page: Page, id: string) => page.getByTestId(`rf__node-${id}`);
const canvas = (page: Page) => page.locator('.react-flow__pane');
const palette = (page: Page) => page.getByRole('group', { name: 'Add to the diagram' });
const panel = (page: Page) => page.getByRole('complementary', { name: 'Details' });
/** A relationship's name on its line. */
const line = (page: Page, name: string) => page.locator('.react-flow__edgelabel-renderer').getByText(name, { exact: true });
const connector = (table: Locator) => table.locator('.react-flow__handle-right');

async function openDiagram(page: Page) {
  await page.goto('/apps/crm/configuration');
  // The first of a run also waits for the dev server to prepare the diagram's own code.
  await expect(box(page, DEAL!)).toBeVisible({ timeout: 20_000 });
}

test('a table is dragged onto the diagram, named in the panel and stays where it was dropped', async ({ page, api }) => {
  const model = crm().install(api);
  await openDiagram(page);

  const area = (await canvas(page).boundingBox())!;
  const piece = (await palette(page).getByRole('button', { name: 'Table', exact: true }).boundingBox())!;
  const drop = { x: area.x + 150, y: area.y + 60 };
  await page.mouse.move(piece.x + 20, piece.y + 10);
  await page.mouse.down();
  await page.mouse.move(piece.x + 40, piece.y + 30, { steps: 4 });
  await page.mouse.move(drop.x, drop.y, { steps: 10 });
  await page.waitForTimeout(150);
  await page.mouse.up();

  const form = panel(page).getByRole('form', { name: 'New table' });
  await form.getByLabel('Name', { exact: true }).fill('Invoice');
  // Nothing is made until it is saved.
  expect(api.requestsTo('POST', CHANGES)).toHaveLength(0);
  await form.getByRole('button', { name: 'Save' }).click();

  await expect(node(page, 'Invoice')).toBeVisible();
  await expect(node(page, 'Invoice').getByText('New', { exact: true })).toBeVisible();
  const made = model.config.tables.at(-1)!;
  expect(made.apiName).toBe('invoice');
  // Its place, and every other table's: from now on none of them moves by itself.
  expect(Object.keys(model.positions).sort()).toEqual([DEAL, COMPANY, PERSON, made.id].sort());
  const at = (await node(page, 'Invoice').boundingBox())!;
  expect(Math.abs(at.x + at.width / 2 - drop.x)).toBeLessThan(15);
  // The one just made is the one to go on with.
  await expect(panel(page).getByRole('heading', { name: 'Invoice' })).toBeVisible();
});

for (const zoom of ['Zoom out', 'Zoom in']) {
  test(`a field type and a choice set dropped on a table become its fields (${zoom.toLowerCase()})`, async ({ page, api }) => {
    const model = crm().install(api);
    await openDiagram(page);
    for (let i = 0; i < 2; i++) await page.getByRole('button', { name: zoom }).click();
    await page.waitForTimeout(400);

    await pointerDrag(palette(page).getByRole('button', { name: 'Date', exact: true }), box(page, COMPANY!));
    await panel(page).getByLabel('Name', { exact: true }).fill('Founded');
    await panel(page).getByRole('button', { name: 'Save' }).click();
    await expect(box(page, COMPANY!).getByText('Founded')).toBeVisible();
    expect(model.config.tables[1]!.fields.at(-1)).toMatchObject({ apiName: 'founded', type: 'date' });
    await expect(box(page, COMPANY!).getByText('Changed')).toBeVisible();

    await pointerDrag(palette(page).getByRole('button', { name: 'Stage', exact: true }), box(page, DEAL!));
    await expect(panel(page).getByLabel('Name', { exact: true })).toHaveValue('Stage');
    await panel(page).getByRole('button', { name: 'Save' }).click();
    await expect(box(page, DEAL!).getByText('Stage')).toBeVisible();
    expect(model.config.tables[0]!.fields.at(-1)).toMatchObject({ apiName: 'stage', type: 'choice', choiceSetId: STAGES.id });
  });
}

test('without dragging: the palette adds to the selected table, the panel adds relationships', async ({ page, api }) => {
  const model = crm().install(api);
  await openDiagram(page);

  await palette(page).getByRole('button', { name: 'Text', exact: true }).click();
  await expect(page.getByText('Select the table to add the field to first.')).toBeVisible();

  await box(page, PERSON!).getByText('Person', { exact: true }).click();
  await palette(page).getByRole('button', { name: 'Text', exact: true }).click();
  await panel(page).getByLabel('Name', { exact: true }).fill('Phone');
  await page.keyboard.press('Enter');
  await expect(box(page, PERSON!).getByText('Phone')).toBeVisible();

  await panel(page).getByRole('heading', { name: 'Relationships' }).locator('..').getByRole('button', { name: 'Add' }).click();
  await panel(page).getByLabel('To table').click();
  await page.getByRole('option', { name: 'Company' }).click();
  await expect(panel(page).getByText('Each “Person” record has one “Company”. One “Company” can have many “Person” records.')).toBeVisible();
  await panel(page).getByLabel('Name', { exact: true }).fill('Employer');
  await panel(page).getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('group', { name: 'Relationship Employer: Person to Company' })).toBeAttached();
  expect(model.config.relationships.at(-1)).toMatchObject({ apiName: 'employer', sourceTableId: PERSON, targetTableId: COMPANY });
});

test('a relationship is drawn from one table to another, or back to itself', async ({ page, api }) => {
  const model = crm().install(api);
  await openDiagram(page);

  await connector(box(page, DEAL!)).hover();
  await page.mouse.down();
  await box(page, PERSON!).hover();
  await page.mouse.up();
  await expect(panel(page).getByText('Each “Deal” record has one “Person”. One “Person” can have many “Deal” records.')).toBeVisible();
  await expect(panel(page).getByLabel('API name')).toHaveValue('person');
  expect(api.requestsTo('POST', CHANGES)).toHaveLength(0);
  await panel(page).getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('group', { name: 'Relationship Person: Deal to Person' })).toBeAttached();
  expect(model.config.relationships.at(-1)).toMatchObject({ kind: 'manyToOne', sourceTableId: DEAL, targetTableId: PERSON });

  // Two between the same tables get names of their own.
  await connector(box(page, DEAL!)).hover();
  await page.mouse.down();
  await box(page, PERSON!).hover();
  await page.mouse.up();
  await expect(panel(page).getByLabel('API name')).toHaveValue('person_2');
  await panel(page).getByRole('button', { name: 'Cancel' }).click();

  await connector(box(page, PERSON!)).hover();
  await page.mouse.down();
  await box(page, PERSON!).getByText('Email', { exact: true }).first().hover();
  await page.mouse.up();
  await expect(panel(page).getByLabel('API name')).toHaveValue('parent_person');
  await panel(page).getByRole('button', { name: 'Save' }).click();
  await expect.poll(() => model.config.relationships.at(-1)).toMatchObject({ sourceTableId: PERSON, targetTableId: PERSON });
});

test('a published relationship keeps its tables, and is opened by its line or its name', async ({ page, api }) => {
  crm().install(api);
  await openDiagram(page);
  const at = await page.locator('.react-flow__edge-interaction').first().evaluate((path: SVGPathElement) => {
    const point = path.getPointAtLength(path.getTotalLength() * 0.3).matrixTransform(path.getScreenCTM()!);
    return { x: point.x, y: point.y };
  });
  await page.mouse.click(at.x, at.y);
  await expect(panel(page).getByRole('form', { name: 'Edit relationship' })).toBeVisible();
  await canvas(page).click({ position: { x: 5, y: 5 } });
  await expect(panel(page).getByRole('form')).toHaveCount(0);
  await page.getByRole('group', { name: 'Relationship Company: Deal to Company' }).focus();
  await page.keyboard.press('Enter');
  await expect(panel(page).getByRole('form', { name: 'Edit relationship' })).toBeVisible();
  await canvas(page).click({ position: { x: 5, y: 5 } });
  await line(page, 'Company').click();

  await expect(panel(page).getByRole('form', { name: 'Edit relationship' })).toBeVisible();
  await expect(panel(page).getByText(/This relationship is published/)).toBeVisible();
  await expect(panel(page).getByLabel('To table')).toBeDisabled();
});

test('changes are undone and redone, deleting included, and what was deleted returns as it was', async ({ page, api }) => {
  const model = crm().install(api);
  await openDiagram(page);
  const before = JSON.stringify(model.config);
  await expect(page.getByRole('button', { name: 'Undo' })).toBeDisabled();

  await box(page, COMPANY!).getByText('Company', { exact: true }).click();
  await panel(page).getByRole('button', { name: 'Delete table' }).click();
  const ask = page.getByRole('dialog');
  await expect(ask.getByText('These relationships go with it: Company.')).toBeVisible();
  await ask.getByRole('button', { name: 'Delete' }).click();
  await expect(box(page, COMPANY!)).toHaveCount(0);
  await expect(ask).toHaveCount(0);

  await page.keyboard.press('Control+z');
  await expect(box(page, COMPANY!)).toBeVisible();
  expect(model.config.relationships).toHaveLength(1);
  const sorted = (config: string) => (JSON.parse(config) as typeof model.config).tables.sort((a, b) => a.id.localeCompare(b.id));
  expect(sorted(JSON.stringify(model.config))).toEqual(sorted(before));

  await page.keyboard.press('Control+Shift+z');
  await expect(box(page, COMPANY!)).toHaveCount(0);
  await page.getByRole('button', { name: 'Undo' }).click();
  await expect(box(page, COMPANY!)).toBeVisible();
  await expect(page.getByRole('button', { name: 'Undo' })).toBeDisabled();
});

test('a large model is in view when it opens, wherever its tables stand', async ({ page, api }) => {
  const model = new FakeModel({
    tables: Array.from({ length: 60 }, (_, i) => table(`00000000-0000-0000-0000-0000000001${String(i).padStart(2, '0')}`, `t${i}`, `Table ${i}`, [field(`g${i}`, 'name', 'Name')])),
  });
  // Nothing near where the canvas starts, and only the tables in view are drawn.
  model.positions = Object.fromEntries(model.config.tables.map((t, i) => [t.id as string, { x: 4000 + (i % 10) * 300, y: 3000 + Math.floor(i / 10) * 200 }]));
  model.install(api);
  await page.goto('/apps/crm/configuration');
  await expect(page.locator('.react-flow__node')).toHaveCount(60, { timeout: 20_000 });
  await expect(node(page, 'Table 0')).toBeInViewport();
  await expect(node(page, 'Table 59')).toBeInViewport();
});

test('far out a table is its name, and full screen fits again until somebody zooms', async ({ page, api }) => {
  const model = new FakeModel({
    tables: Array.from({ length: 60 }, (_, i) => table(`00000000-0000-0000-0000-0000000001${String(i).padStart(2, '0')}`, `t${i}`, `Table ${i}`, [field(`g${i}`, 'name', 'Given name')])),
  });
  model.positions = Object.fromEntries(model.config.tables.map((t, i) => [t.id as string, { x: (i % 10) * 300, y: Math.floor(i / 10) * 200 }]));
  model.install(api);
  model.apply([{ op: 'update', type: 'table', target: model.config.tables[0]!.id, value: { description: 'Changed' } }]);
  await page.goto('/apps/crm/configuration');
  await expect(node(page, 'Table 59')).toBeInViewport({ timeout: 20_000 });
  await expect(node(page, 'Table 0').getByTitle('Changed')).toBeVisible();
  const zoom = () => page.locator('.react-flow__viewport').evaluate((v) => new DOMMatrix(getComputedStyle(v).transform).a);
  const small = await zoom();
  expect(small).toBeLessThan(0.4);
  await expect(page.getByText('Given name')).toHaveCount(0);

  await page.getByRole('button', { name: 'Full screen' }).click();
  await expect.poll(zoom).toBeGreaterThan(small * 1.3);
  await page.getByRole('button', { name: 'Exit full screen' }).click();
  await expect.poll(zoom).toBeCloseTo(small, 3);

  for (let i = 0; i < 7; i++) await page.getByRole('button', { name: 'Zoom in' }).click();
  await expect(page.getByText('Given name').first()).toBeVisible();
  await expect.poll(async () => { const a = await zoom(); await page.waitForTimeout(150); return (await zoom()) === a; }).toBe(true);
  const mine = await zoom();
  await page.getByRole('button', { name: 'Full screen' }).click();
  await expect.poll(async () => (await canvas(page).boundingBox())!.width).toBeGreaterThan(700);
  await page.waitForTimeout(300);
  expect(await zoom()).toBe(mine);
});

test('a colleague\'s change appears, and is not undone with mine', async ({ page, api, hub }) => {
  const model = crm().install(api);
  await openDiagram(page);
  await box(page, DEAL!).getByText('Amount').click();
  await panel(page).getByLabel('Name', { exact: true }).fill('Value');
  await panel(page).getByRole('button', { name: 'Save' }).click();
  await expect(box(page, DEAL!).getByText('Value')).toBeVisible();

  model.apply([{ op: 'update', type: 'field', target: 'f2', value: { displayName: 'Worth' } }]);
  await hub.connected;
  hub.resourceChanged('plugin:dynamic-apps:model');
  await expect(box(page, DEAL!).getByText('Worth')).toBeVisible();

  await page.getByRole('button', { name: 'Undo' }).click();
  await expect(page.getByText(/This can't be undone/)).toBeVisible();
  expect(model.config.tables[0]!.fields[1]!.displayName).toBe('Worth');
});

test('a form left open does not put back access a colleague has closed meanwhile', async ({ page, api, hub }) => {
  const model = crm();
  model.config.tables[0]!.public = { read: 'all', create: true, updateOwn: false, deleteOwn: false };
  model.install(api);
  await openDiagram(page);
  await box(page, DEAL!).getByText('Deal', { exact: true }).click();
  await panel(page).getByRole('button', { name: 'Change' }).click();
  const form = panel(page).getByRole('form', { name: 'Site access: Deal' });
  await form.getByLabel('change own').click();

  const closed = { read: 'none', create: false, updateOwn: false, deleteOwn: false };
  model.apply([{ op: 'update', type: 'table', target: DEAL, value: { public: closed } }]);
  await hub.connected;
  hub.resourceChanged('plugin:dynamic-apps:model');
  await expect(box(page, DEAL!).getByText(/^Read:/)).toHaveCount(0);

  await form.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText(/changed this while you had it open/)).toBeVisible();
  expect(model.config.tables[0]!.public).toEqual(closed);

  // Opened again, it starts from what the colleague left.
  await form.getByRole('button', { name: 'Cancel' }).click();
  await panel(page).getByRole('button', { name: 'Change' }).click();
  await form.getByLabel('change own').click();
  await form.getByRole('button', { name: 'Save' }).click();
  await expect(box(page, DEAL!).getByText('change own', { exact: true })).toBeVisible();
  expect(model.config.tables[0]!.public).toEqual({ ...closed, updateOwn: true, rules: [] });
});

test('changes made quickly after one another wait for each other', async ({ page, api }) => {
  const model = crm().install(api);
  await openDiagram(page);
  await box(page, PERSON!).getByText('Person', { exact: true }).click();
  for (const name of ['Phone', 'Street', 'City']) {
    await palette(page).getByRole('button', { name: 'Text', exact: true }).click();
    await panel(page).getByLabel('Name', { exact: true }).fill(name);
    await page.keyboard.press('Enter');
    await expect(panel(page).getByRole('form')).toHaveCount(0);
  }
  await expect(box(page, PERSON!).getByText('City')).toBeVisible();
  expect(model.config.tables[2]!.fields.map((f) => f.displayName)).toEqual(['Email', 'Phone', 'Street', 'City']);
  await expect(page.getByText(/changed elsewhere/)).toHaveCount(0);
});

test('by keyboard a table is selected and moved, saved as one move and undone as one', async ({ page, api }) => {
  const model = crm().install(api);
  await openDiagram(page);
  const start = (await box(page, PERSON!).boundingBox())!;

  await box(page, PERSON!).focus();
  await page.keyboard.press('Enter');
  await expect(panel(page).getByRole('heading', { name: 'Person' })).toBeVisible();
  await box(page, PERSON!).focus();
  for (let i = 0; i < 6; i++) await page.keyboard.press('Shift+ArrowDown');

  await expect.poll(() => api.requestsTo('PUT', LAYOUT).length).toBe(1);
  await page.waitForTimeout(500);
  expect(api.requestsTo('PUT', LAYOUT)).toHaveLength(1);
  const moved = model.positions[PERSON!]!;
  expect((await box(page, PERSON!).boundingBox())!.y).toBeGreaterThan(start.y + 10);
  // Moving a box is nothing to publish.
  expect(api.requestsTo('POST', CHANGES)).toHaveLength(0);

  await page.getByRole('button', { name: 'Undo' }).click();
  await expect.poll(() => model.positions[PERSON!]!.y).toBeLessThan(moved.y);
  await expect.poll(async () => Math.round((await box(page, PERSON!).boundingBox())!.y)).toBe(Math.round(start.y));
});

test('a form with something typed in it is not left without asking', async ({ page, api }) => {
  crm().install(api);
  await openDiagram(page);
  await box(page, DEAL!).getByText('Amount').click();
  await panel(page).getByLabel('Name', { exact: true }).fill('Something');

  await box(page, COMPANY!).getByText('Company', { exact: true }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click();
  await expect(panel(page).getByLabel('Name', { exact: true })).toHaveValue('Something');

  await box(page, COMPANY!).getByText('Company', { exact: true }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Leave' }).click();
  await expect(panel(page).getByRole('heading', { name: 'Company' })).toBeVisible();
});

test('the diagram fills the screen and goes back, and the list is a click away', async ({ page, api }) => {
  crm().install(api);
  await openDiagram(page);
  await page.getByRole('button', { name: 'Full screen' }).click();
  await expect.poll(async () => (await page.getByRole('toolbar', { name: 'Diagram tools' }).boundingBox())!.width).toBe(page.viewportSize()!.width);
  await page.getByRole('button', { name: 'Exit full screen' }).click();
  await page.getByRole('button', { name: 'List', exact: true }).click();
  await expect(page.getByRole('table')).toBeVisible();
  await page.reload();
  await expect(page.getByRole('table')).toBeVisible();
});

test.describe('for who may look and not change', () => {
  test('where deployments manage the app, it says so and nothing can be edited', async ({ page, api }) => {
    const model = crm();
    model.managed = true;
    model.install(api);
    await openDiagram(page);
    await expect(page.getByText(/arrives here by deployment/)).toBeVisible();
    await expect(palette(page)).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Arrange' })).toHaveCount(0);

    await box(page, DEAL!).getByText('Deal', { exact: true }).click();
    await expect(panel(page).getByRole('heading', { name: 'Deal' })).toBeVisible();
    await expect(panel(page).getByRole('button', { name: /Add|Edit|Delete/ })).toHaveCount(0);
  });

  test.describe('without the permission', () => {
    test.use({ grants: CRM_GRANTS.filter((g) => !g.endsWith(':model-write')) });
    test('the diagram is there to read', async ({ page, api }) => {
      crm().install(api);
      await openDiagram(page);
      await expect(palette(page)).toHaveCount(0);
      await line(page, 'Company').click();
      await expect(panel(page).getByText(/Each “Deal” record has one “Company”/)).toBeVisible();
    });
  });
});

test.describe('by touch', () => {
  test.use({ hasTouch: true });
  test('a field is dropped on a table and a relationship drawn', async ({ page, api }) => {
    crm().install(api);
    await openDiagram(page);
    await touchDrag(palette(page).getByRole('button', { name: 'Date', exact: true }), box(page, COMPANY!));
    await expect(panel(page).getByRole('form', { name: 'Add field' })).toBeVisible();
    await panel(page).getByRole('button', { name: 'Cancel' }).click();

    await touchDrag(connector(box(page, DEAL!)), box(page, PERSON!));
    await expect(panel(page).getByText(/Each “Deal” record has one “Person”/)).toBeVisible();
  });
});

test('has no serious accessibility violations, in light or dark', async ({ page, api }) => {
  const model = crm();
  // With everything a table can show.
  model.config.tables[0]!.public = { read: 'own', create: true, updateOwn: false, deleteOwn: false, rules: [{ path: ['company'], field: 'name', matches: 'user.email', read: true, update: false, delete: false }] };
  model.install(api);
  installFunctions(api);
  for (const scheme of ['light', 'dark'] as const) {
    await page.emulateMedia({ colorScheme: scheme, reducedMotion: 'reduce' });
    await openDiagram(page);
    await expect(box(page, DEAL!).getByText('Runs notify')).toBeVisible();
    await box(page, DEAL!).getByText('Deal', { exact: true }).click();
    const { violations } = await new AxeBuilder({ page }).include('.react-flow').include('aside[aria-label="Details"]').include('[role="toolbar"]').include('[aria-label="Add to the diagram"]').analyze();
    expect(violations.filter((v) => v.impact === 'serious' || v.impact === 'critical').flatMap((v) => v.nodes.map((n) => `${v.id}: ${n.target.join(' ')} ${n.failureSummary}`))).toEqual([]);
  }
});

test('what the site may do is shown on the table, changed in the panel and undone like the rest', async ({ page, api }) => {
  const model = crm().install(api);
  await openDiagram(page);
  await box(page, DEAL!).getByText('Deal', { exact: true }).click();
  await expect(panel(page).getByText('Closed to the site.')).toBeVisible();

  await panel(page).getByRole('button', { name: 'Change' }).click();
  const form = panel(page).getByRole('form', { name: 'Site access: Deal' });
  await form.getByLabel('Read', { exact: true }).click();
  await page.getByRole('option', { name: 'own records' }).click();

  // Something was chosen: it is not dropped in silence.
  await box(page, COMPANY!).getByText('Company', { exact: true }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Cancel' }).click();

  await form.getByRole('button', { name: 'Add rule' }).click();
  await form.getByLabel('then via').click();
  await page.getByRole('option', { name: 'company → companies' }).click();
  await form.getByLabel('Field of companies').click();
  await page.getByRole('option', { name: 'name' }).click();
  await form.getByRole('button', { name: 'Save' }).click();

  await expect(box(page, DEAL!).getByText('Read: own records, row rules')).toBeVisible();
  expect(model.config.tables[0]!.public).toMatchObject({ read: 'own', rules: [{ path: ['company'], field: 'name' }] });
  await expect(panel(page).getByText(/dashed lines/)).toBeVisible();
  await expect(page.locator('.react-flow__edge-path[style*="dasharray"]')).toHaveCount(1);

  await page.getByRole('button', { name: 'Access', exact: true }).click();
  await expect(box(page, DEAL!).getByText(/row rules/)).toHaveCount(0);
  await page.getByRole('button', { name: 'Undo' }).click();
  await expect(panel(page).getByText('Closed to the site.')).toBeVisible();
});

test('functions are named on the tables that start them or that they use, and lead to their code', async ({ page, api }) => {
  crm().install(api);
  installFunctions(api);
  await openDiagram(page);
  await expect(box(page, DEAL!).getByText('Runs notify')).toBeVisible();
  await expect(box(page, COMPANY!).getByText('Used by notify')).toBeVisible();

  await box(page, PERSON!).getByText('Person', { exact: true }).click();
  await expect(panel(page).getByText('No function works with this table yet.')).toBeVisible();
  await expect(panel(page).getByRole('button', { name: 'Automate with AI' })).toBeVisible();
  await box(page, DEAL!).getByText('Deal', { exact: true }).click();
  await panel(page).getByRole('button', { name: /notify/ }).click();
  await expect(page).toHaveURL(/\/apps\/fn\/code$/);
});

test('a table that very many functions use lists the first of them', async ({ page, api }) => {
  crm().install(api);
  installFunctions(api, { live: 1, builds: [], functions: [
    ...Array.from({ length: 30 }, (_, i) => ({ name: `use-${i}`, triggers: [], http: [], uses: { tables: { 'crm.deals': ['read'] } } })),
    { name: 'started', triggers: [{ kind: 'row', table: 'crm.deals', event: 'created' }], http: [], uses: {} },
  ] });
  await openDiagram(page);
  await box(page, DEAL!).getByText('Deal', { exact: true }).click();
  await expect(panel(page).getByRole('heading', { name: 'Functions (31)' })).toBeVisible();
  await expect(panel(page).getByRole('button', { name: /^started/ })).toBeVisible();
  await expect(panel(page).getByTitle('Open code')).toHaveCount(10);
  await panel(page).getByRole('button', { name: '+21 more' }).click();
  await expect(panel(page).getByTitle('Open code')).toHaveCount(31);
});

test('who may not see functions gets the diagram without them', async ({ page, api }) => {
  crm().install(api);
  installFunctions(api, ({ route }: { route: import('@playwright/test').Route }) =>
    route.fulfill({ status: 403, contentType: 'application/json', body: '{}' }).then(() => undefined));
  await openDiagram(page);
  await box(page, DEAL!).getByText('Deal', { exact: true }).click();
  await expect(panel(page).getByText('Closed to the site.')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Functions', exact: true })).toHaveCount(0);
  await expect(panel(page).getByRole('heading', { name: 'Functions' })).toHaveCount(0);
});
