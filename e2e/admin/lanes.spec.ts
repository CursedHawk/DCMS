import { test, expect } from '../fixtures/test';
import { TENANT } from '../fixtures/data';
import { pointerDrag } from '../fixtures/dnd';

/**
 * Lanes (ADR 0046): the switch groups environments by lane, the strip under the top bar says where
 * you are working and which solution new items join, items say which solution they are in, and
 * Settings → Environments is a board of lanes.
 */

const DEV = 'aaaaaaaa-0000-0000-0000-0000000000d1';
const FIX = 'aaaaaaaa-0000-0000-0000-0000000000f1';
const HR = 'aaaaaaaa-0000-0000-0000-0000000000e1';
const HR_DEV = 'aaaaaaaa-0000-0000-0000-0000000000e2';
const HR_LIVE = 'aaaaaaaa-0000-0000-0000-0000000000e3';
const CRM = 'bbbbbbbb-0000-0000-0000-000000000001';

const stage = (id: string, name: string, order: number, laneId: string, extra: object = {}) => ({
  id, name, order, laneId, purpose: 'stage', isProduction: id === TENANT.tenantId, promotesFrom: [], forkedFrom: null,
  isMember: true, ready: true, ...extra,
});

const LANES = {
  enabled: true,
  workspaceId: TENANT.tenantId,
  lanes: [
    { id: TENANT.tenantId, name: 'Website', color: 'harbor', order: 0, isMain: true },
    { id: HR, name: 'HR', color: 'lagoon', order: 1, isMain: false },
  ],
  environments: [
    stage(DEV, 'development', -1, TENANT.tenantId),
    stage(TENANT.tenantId, 'production', 0, TENANT.tenantId, { promotesFrom: [DEV] }),
    stage(FIX, 'development-fix', -1, TENANT.tenantId, { purpose: 'feature', forkedFrom: DEV, promotesFrom: [DEV] }),
    stage(HR_DEV, 'hr-dev', -1, HR),
    stage(HR_LIVE, 'hr-live', 0, HR, { promotesFrom: [HR_DEV] }),
  ],
};

const SOLUTIONS = {
  preferred: null,
  solutions: [
    { id: TENANT.tenantId, uniqueName: 'main', displayName: 'Main', description: null, repository: null, isMain: true, installedHere: true, installs: [] },
    { id: CRM, uniqueName: 'crm', displayName: 'CRM', description: null, repository: 'r', isMain: false, installedHere: true, installs: [] },
  ],
};

test.beforeEach(({ api }) => {
  api.on('GET', '/api/admin/environments', LANES);
  api.on('GET', '/api/admin/solutions', SOLUTIONS);
  api.on('PUT', '/api/admin/solutions/preferred', null);
});

test('the switch lists environments lane by lane, temporary ones under their stage', async ({ page }) => {
  await page.goto('/media');
  await page.getByRole('button', { name: /Switch environment/ }).click();
  const website = page.getByRole('region', { name: 'Website lane' });
  await expect(website.getByRole('button')).toHaveText([/^development/, /^development-fix.*temporary/, /^production.*live/]);
  await expect(page.getByRole('region', { name: 'HR lane' }).getByRole('button')).toHaveText([/^hr-dev/, /^hr-live.*live/]);
  await expect(page.getByRole('button', { name: 'Manage lanes and environments' })).toBeVisible();
});

test('the strip says where you work and changes which solution new items join', async ({ page, api }) => {
  await page.goto('/media');
  const strip = page.getByRole('region', { name: 'Where you are working' });
  await expect(strip).toContainText('Website lane');
  await expect(strip).toContainText('production, stage 2 of 2');
  await expect(strip).toContainText('Live: changes here reach visitors');

  await strip.getByRole('button', { name: /Solution for what you make here: Main/ }).click();
  await page.getByRole('menuitem', { name: 'CRM' }).click();
  await expect.poll(() => api.requestsTo('PUT', '/api/admin/solutions/preferred').map((r) => r.body)).toEqual([{ solution: CRM }]);
});

test('an item says which solution it is in', async ({ page, api }) => {
  api.on('GET', '/api/admin/solutions/owners', { preferred: null, items: [{ kind: 'roles', key: 'Editors', itemId: null, solutionId: CRM }] });
  api.on('GET', '/api/admin/roles', [
    { id: 'r1', name: 'Editors', isSystem: false, permissions: ['content:read'], memberCount: 0 },
    { id: 'r2', name: 'Auditors', isSystem: false, permissions: ['audit:read'], memberCount: 0 },
  ]);
  await page.goto('/settings/roles');
  const row = (name: string) => page.getByRole('row').filter({ hasText: name });
  await expect(row('Editors').getByRole('link', { name: 'In CRM' })).toBeVisible();
  await expect(row('Auditors').getByRole('link', { name: 'In Main' })).toBeVisible();
  // ADR 0048: with stages, Environments is in the Workspace menu, not a Settings section.
  await expect(page.getByRole('navigation', { name: 'Settings' }).getByRole('link', { name: /^Domains/ })).toBeVisible();
  await expect(page.getByRole('navigation', { name: 'Settings' }).getByRole('link', { name: /^Environments/ })).toHaveCount(0);
});

test('a solution’s pipeline draws no arrow from one lane into another', async ({ page, api }) => {
  const install = (environmentId: string) => ({
    environmentId, branch: 'x', headCommit: 'abc', promotesFrom: [], requiredApprovals: 0, branchSources: null, autoDeployFrom: null, version: null, managed: false,
  });
  api.on('GET', '/api/admin/solutions', { ...SOLUTIONS, solutions: [SOLUTIONS.solutions[0], { ...SOLUTIONS.solutions[1], installs: [DEV, TENANT.tenantId, HR_DEV, HR_LIVE].map(install) }] });
  await page.goto(`/solutions/${CRM}`);
  const stage = (name: string) => page.getByRole('main').getByRole('listitem').filter({ hasText: new RegExp(`^${name}`) });
  await expect(stage('production').locator('svg')).toHaveCount(1);
  await expect(stage('hr-dev').locator('svg')).toHaveCount(0);
  await expect(stage('hr-live').locator('svg')).toHaveCount(1);
});

test('the board shows each lane and makes a service lane with its first stage', async ({ page, api }) => {
  api.on('POST', '/api/admin/environments', ({ body }: { body: unknown }) => ({ ...LANES.environments[3], name: (body as { name: string }).name }));
  await page.goto('/settings/environments');
  await expect(page.getByRole('heading', { name: 'Website lane' })).toBeVisible();
  await expect(page.getByRole('list', { name: 'HR lane' }).getByRole('button', { name: /^hr-live/ })).toContainText('Takes deployments from hr-dev');

  await page.getByRole('button', { name: 'New service lane' }).click();
  const lane = page.getByRole('dialog', { name: 'New service lane' });
  await lane.getByLabel('Lane name').fill('Billing');
  await lane.getByRole('button', { name: 'Ochre' }).click();
  await lane.getByRole('button', { name: 'Create lane' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/lanes').map((r) => r.body)).toEqual([{ name: 'Billing', color: 'ochre' }]);

  // Straight on to its first stage, in the new lane.
  const stageDialog = page.getByRole('dialog', { name: 'New environment' });
  await stageDialog.getByLabel('Name').fill('billing-dev');
  await stageDialog.getByRole('radio', { name: /^Empty/ }).click();
  await stageDialog.getByRole('button', { name: 'Create billing-dev' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments').map((r) => r.body))
    .toEqual([{ name: 'billing-dev', empty: true, lane: 'lane-new', position: 0 }]);
});

test('a stage is moved by its handle or its settings, once the new route is confirmed', async ({ page, api }) => {
  const url = `/api/admin/environments/lanes/${HR}/stages`;
  api.on('GET', `${url}/preview`, {
    stages: [
      { id: HR_LIVE, name: 'hr-live', before: ['hr-dev'], after: [] },
      { id: HR_DEV, name: 'hr-dev', before: [], after: ['hr-live'], auto: { before: null, after: 'hr-live' } },
    ],
    solutions: ['CRM'],
    live: { before: 'hr-live', after: 'hr-dev' },
  });
  let moved = false;
  api.on('PUT', url, () => {
    moved = true;
    return null;
  });
  api.on('GET', '/api/admin/environments', () =>
    moved
      ? { ...LANES, environments: LANES.environments.map((e) => (e.id === HR_DEV ? { ...e, order: 0, promotesFrom: [HR_LIVE] } : e.id === HR_LIVE ? { ...e, order: -1, promotesFrom: [] } : e)) }
      : LANES,
  );
  await page.goto('/settings/environments');
  const hr = page.getByRole('list', { name: 'HR lane' });
  const names = () => hr.getByRole('button', { name: /^hr-(dev|live)/ }).evaluateAll((all) => all.map((b) => b.textContent!.match(/^hr-(dev|live)/)![0]));
  await expect.poll(names).toEqual(['hr-dev', 'hr-live']);
  // Production keeps its place, and the only stage before it has nowhere to go.
  await expect(page.getByRole('button', { name: 'Reorder production' })).toBeHidden();

  // Not confirmed: back where it was.
  const handle = (name: string) => hr.getByRole('button', { name: `Reorder ${name}` });
  await pointerDrag(handle('hr-dev'), handle('hr-live'));
  const dialog = page.getByRole('dialog', { name: 'Move hr-dev?' });
  await expect(dialog).toContainText('hr-live → hr-dev');
  await expect(dialog).toContainText('What deploys by itself');
  await expect(dialog).toContainText('The pipelines of these solutions follow the same order: CRM.');
  await expect(dialog).toContainText('hr-dev becomes the live stage of this lane instead of hr-live.');
  await dialog.getByRole('button', { name: 'Cancel' }).click();
  await expect.poll(names).toEqual(['hr-dev', 'hr-live']);
  expect(api.requestsTo('PUT', url)).toHaveLength(0);

  await pointerDrag(handle('hr-dev'), handle('hr-live'));
  await dialog.getByRole('button', { name: 'Move', exact: true }).click();
  await expect.poll(() => api.requestsTo('PUT', url).map((r) => r.body)).toEqual([{ ids: [HR_LIVE, HR_DEV] }]);
  await expect.poll(names).toEqual(['hr-live', 'hr-dev']);

  // The same from the stage's own settings, one save for the whole lane.
  await hr.getByRole('button', { name: /^hr-live/ }).click();
  await page.getByRole('button', { name: 'Move later' }).click();
  await page.getByRole('dialog', { name: 'Move hr-live?' }).getByRole('button', { name: 'Move', exact: true }).click();
  await expect.poll(() => api.requestsTo('PUT', url).at(-1)?.body).toEqual({ ids: [HR_DEV, HR_LIVE] });
  expect(api.requestsTo('PATCH', `/api/admin/environments/${HR_LIVE}`)).toHaveLength(0);
});

test('service lanes are dragged or stepped into another order, the main one staying first', async ({ page, api }) => {
  const BILLING = 'aaaaaaaa-0000-0000-0000-0000000000b1';
  let lanes = [...LANES.lanes, { id: BILLING, name: 'Billing', color: 'ochre', order: 2, isMain: false }];
  api.on('GET', '/api/admin/environments', () => ({ ...LANES, lanes }));
  api.on('PUT', '/api/admin/environments/lanes/order', ({ body }) => {
    const { ids } = body as { ids: string[] };
    lanes = [lanes[0]!, ...ids.map((id) => lanes.find((l) => l.id === id)!)];
    return null;
  });
  const orders = () => api.requestsTo('PUT', '/api/admin/environments/lanes/order').map((r) => (r.body as { ids: string[] }).ids);
  await page.goto('/settings/environments');
  const headings = page.getByRole('main').getByRole('heading', { level: 2, name: / lane$/ });
  await expect(headings).toHaveText(['Website lane', 'HR lane', 'Billing lane']);
  await expect(page.getByRole('button', { name: 'Reorder Website lane' })).toBeHidden();

  await pointerDrag(page.getByRole('button', { name: 'Reorder HR lane' }), page.getByRole('button', { name: 'Reorder Billing lane' }));
  await expect(headings).toHaveText(['Website lane', 'Billing lane', 'HR lane']);
  await expect.poll(orders).toEqual([[BILLING, HR]]);

  await expect(page.getByRole('button', { name: 'Move the Billing lane up' })).toBeDisabled();
  await page.getByRole('button', { name: 'Move the HR lane up' }).click();
  await expect(headings).toHaveText(['Website lane', 'HR lane', 'Billing lane']);
  await expect.poll(orders).toEqual([[BILLING, HR], [HR, BILLING]]);
});
