import { test, expect } from '../fixtures/test';
import { TENANT } from '../fixtures/data';

/**
 * Deployments (ADR 0026, 0028): this environment's unpublished changes cut into a migration; a pending
 * deployment reviewed change by change, a conflict decided before Deploy is possible; and the
 * latest migration rolled back from the history.
 */

const DEV = 'aaaaaaaa-0000-0000-0000-0000000000d1';
const ENVIRONMENTS = {
  enabled: true,
  workspaceId: TENANT.tenantId,
  environments: [
    { id: DEV, name: 'development', order: -1, purpose: 'stage', isProduction: false, promotesFrom: [], isMember: true },
    { id: TENANT.tenantId, name: 'production', order: 0, purpose: 'stage', isProduction: true, promotesFrom: [DEV], isMember: true },
  ],
};
const change = (id: string, outcome: string | null, before: unknown, after: unknown, current?: unknown) => ({
  id, kind: id.split('/')[0], key: id.slice(id.indexOf('/') + 1), label: id.slice(id.indexOf('/') + 1), op: before == null ? 'add' : 'update',
  before, after, current, outcome,
});
const migration = (migrationId: string, name: string, changes: unknown[]) => ({
  migrationId, name, description: null, origin: DEV, originName: 'development', authorEmail: 'dev@acme.test',
  createdAt: '2026-10-26T10:00:00Z', appliedAt: '2026-10-26T10:00:00Z', rolledBackAt: null, resolutions: {}, changes,
});

test.beforeEach(({ api }) => {
  api.on('GET', '/api/admin/environments', ENVIRONMENTS);
  api.on('GET', '/api/admin/environments/pending', []);
  api.on('GET', '/api/admin/environments/code-status', []);
});

test('deploying asks first when code is not committed or built, naming each', async ({ page, api }) => {
  api.on('GET', '/api/admin/environments/pending', [{
    migration: migration('m5', 'Shop code', []),
    changes: [change('sites/shop', null, { Name: 'Shop' }, { Name: 'Shop 2' })],
  }]);
  api.on('GET', '/api/admin/environments/code-status', [
    { kind: 'sites', key: 'shop', name: 'Shop', id: 's1', live: 'a', built: 'a', unbuilt: false, drafts: ['main'] },
    { kind: 'functions', key: 'orders', name: 'Orders', id: 'b1', live: 'b', built: 'a', unbuilt: true, drafts: [] },
    { kind: 'sites', key: 'blog', name: 'Blog', id: 's2', live: 'c', built: 'c', unbuilt: false, drafts: [] },
  ]);
  api.on('POST', '/api/admin/environments/pending/apply', { jobId: 'j5' });
  await page.goto('/deployments');

  await page.getByRole('button', { name: 'Deploy', exact: true }).click();
  const dialog = page.getByRole('alertdialog').or(page.getByRole('dialog'));
  await expect(dialog.getByText('Shop: edits not committed on main')).toBeVisible();
  await expect(dialog.getByText('Orders: its latest commit is not built yet')).toBeVisible();
  await expect(dialog.getByText('Blog')).toHaveCount(0);
  // It asks about the code of the environment the deployment comes from.
  expect(api.requestsTo('GET', '/api/admin/environments/code-status').map((r) => r.query.get('of'))).toContain(DEV);
  await dialog.getByRole('button', { name: 'Go on with the last committed code' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/pending/apply').map((r) => r.body))
    .toEqual([{ from: DEV, upTo: 'm5', resolutions: {} }]);
});

test('unpublished changes become a named migration', async ({ page, api }) => {
  api.on('GET', '/api/admin/environments/changes', [change('roles/Editors', null, null, { System: false, Permissions: ['content:read'] })]);
  api.on('POST', '/api/admin/environments/migrations', { jobId: 'j-commit' });
  await page.goto('/deployments?tab=changes');

  await expect(page.getByRole('heading', { name: 'Deployments', level: 1 })).toBeVisible();
  await expect(page.getByText('Editors')).toBeVisible();
  await page.getByLabel('Migration name').fill('Add editors');
  await page.getByRole('button', { name: 'Create migration of 1 change' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/migrations').map((r) => r.body))
    .toEqual([{ name: 'Add editors' }]);
});

test('a change left unticked stays out of the migration', async ({ page, api }) => {
  api.on('GET', '/api/admin/environments/changes', [
    change('roles/Editors', null, null, { System: false, Permissions: ['content:read'] }),
    change('roles/Reviewers', null, null, { System: false, Permissions: ['content:read'] }),
  ]);
  api.on('POST', '/api/admin/environments/migrations', { jobId: 'j-commit' });
  await page.goto('/deployments?tab=changes');

  await page.getByRole('checkbox', { name: 'Include Reviewers in the migration' }).click();
  await page.getByLabel('Migration name').fill('Editors');
  await page.getByRole('button', { name: 'Create migration of 1 change' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/migrations').map((r) => r.body))
    .toEqual([{ name: 'Editors', changes: ['roles/Editors'] }]);
});

test('published content goes into a migration only when ticked', async ({ page, api }) => {
  api.on('GET', '/api/admin/environments/changes', [
    change('roles/Editors', null, null, { System: false, Permissions: ['content:read'] }),
    change('content/news/post/hello', null, null, { title: 'Hello' }),
  ]);
  api.on('POST', '/api/admin/environments/migrations', { jobId: 'j-commit' });
  await page.goto('/deployments?tab=changes');

  await expect(page.getByRole('checkbox', { name: 'Include news/post/hello in the migration' })).not.toBeChecked();
  await page.getByLabel('Migration name').fill('Editors');
  await page.getByRole('button', { name: 'Create migration of 1 change' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/migrations').map((r) => r.body))
    .toEqual([{ name: 'Editors', changes: ['roles/Editors'] }]);
});

test('a conflict must be decided before the deployment can run', async ({ page, api }) => {
  api.on('GET', '/api/admin/environments/pending', [{
    migration: migration('m2', 'Editors publish', []),
    changes: [change('roles/Editors', 'conflict', { Permissions: ['content:read'] }, { Permissions: ['content:publish'] }, { Permissions: ['media:read'] })],
  }]);
  api.on('POST', '/api/admin/environments/pending/apply', { jobId: 'j1' });
  await page.goto('/deployments');

  await expect(page.getByRole('heading', { name: 'Waiting to deploy from development' })).toBeVisible();
  const deploy = page.getByRole('button', { name: 'Deploy', exact: true });
  await expect(deploy).toBeDisabled();
  // The conflict opens with what is here now beside the before and after.
  await expect(page.getByText('In this environment now')).toBeVisible();

  await page.getByLabel('Overwrite with the deployed version').check();
  await deploy.click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/pending/apply').map((r) => r.body))
    .toEqual([{ from: DEV, upTo: 'm2', resolutions: { 'm2/roles/Editors': 'overwrite' } }]);
});

test('a conflict can be decided path by path, keeping what merged cleanly', async ({ page, api }) => {
  const app = (label: string, color: string) => ({ tables: [{ id: 't1', label, color }] });
  api.on('GET', '/api/admin/environments/pending', [{
    migration: migration('m3', 'Deal colours', []),
    changes: [{
      ...change('dynamic-apps/crm', 'conflict', app('Deals', 'red'), app('Their deals', 'blue'), app('Our deals', 'red')),
      merged: app('Their deals', 'blue'),
      conflicts: [{ path: '/tables/t1/label', ours: 'Our deals', theirs: 'Their deals' }],
    }],
  }]);
  api.on('POST', '/api/admin/environments/pending/apply', { jobId: 'j3' });
  await page.goto('/deployments');

  const deploy = page.getByRole('button', { name: 'Deploy', exact: true });
  await expect(deploy).toBeDisabled();
  await expect(page.getByText('/tables/t1/label').first()).toBeVisible();
  await page.getByLabel("Keep this environment's", { exact: true }).check();
  await deploy.click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/pending/apply').map((r) => r.body))
    .toEqual([{ from: DEV, upTo: 'm3', resolutions: { 'm3/dynamic-apps/crm#/tables/t1/label': 'ours' } }]);
});

test('a merging change can be left out here', async ({ page, api }) => {
  api.on('GET', '/api/admin/environments/pending', [{
    migration: migration('m4', 'Shop code', []),
    changes: [{ ...change('sites/shop', 'merge', { Release: 'a' }, { Release: 'b' }, { Release: 'c' }), merged: { Release: 'b' } }],
  }]);
  api.on('POST', '/api/admin/environments/pending/apply', { jobId: 'j4' });
  await page.goto('/deployments');

  // A site's code can still clash where git lays it on; nothing forces it in.
  await page.locator('summary', { hasText: 'Merges' }).click();
  await page.getByLabel('Skip this change here').check();
  await page.getByRole('button', { name: 'Deploy', exact: true }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/pending/apply').map((r) => r.body))
    .toEqual([{ from: DEV, upTo: 'm4', resolutions: { 'm4/sites/shop': 'skip' } }]);
});

test('the latest migration rolls back after its plan is shown', async ({ page, api }) => {
  api.on('GET', '/api/admin/environments/migrations', [migration('m1', 'Add editors', [change('roles/Editors', null, null, { Permissions: [] })])]);
  api.on('GET', '/api/admin/environments/migrations/:id/rollback', {
    migration: migration('m1', 'Add editors', []),
    changes: [change('roles/Editors', 'apply', { Permissions: [] }, null, { Permissions: [] })],
  });
  api.on('POST', '/api/admin/environments/migrations/:id/rollback', { jobId: 'j2' });
  await page.goto('/deployments?tab=history');

  await page.getByRole('button', { name: 'Roll back' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByText('Roll back Add editors?')).toBeVisible();
  await dialog.getByRole('button', { name: 'Roll back' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/migrations/m1/rollback').length).toBe(1);
});

test('a migration cut here is withdrawn, never rolled back over this environment’s own work', async ({ page, api }) => {
  api.on('GET', '/api/admin/environments/migrations', [{ ...migration('m1', 'Add editors', [change('roles/Editors', null, null, { Permissions: [] })]), cutHere: true }]);
  api.on('POST', '/api/admin/environments/migrations/:id/withdraw', { jobId: 'j-withdraw' });
  await page.goto('/deployments?tab=history');

  await expect(page.getByRole('button', { name: 'Roll back' })).toHaveCount(0);
  await page.getByRole('button', { name: 'Withdraw' }).click();
  const dialog = page.getByRole('alertdialog').or(page.getByRole('dialog'));
  await expect(dialog).toContainText('Nothing in this environment changes.');
  await dialog.getByRole('button', { name: 'Withdraw' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/migrations/m1/withdraw').length).toBe(1);
});

test('a solution has its own changes and commits, picked above the tabs', async ({ page, api }) => {
  const HR = 'bbbbbbbb-0000-0000-0000-0000000000a1';
  const install = (environmentId: string) => ({
    environmentId, branch: 'production', headCommit: 'abc', promotesFrom: [DEV], requiredApprovals: 0,
    branchSources: null, autoDeployFrom: null, version: null, managed: false,
  });
  api.on('GET', '/api/admin/solutions', {
    preferred: HR,
    solutions: [
      { id: TENANT.tenantId, uniqueName: 'main', displayName: 'Main', description: null, repository: 'acme/configuration', isMain: true, installedHere: true, installs: [] },
      { id: HR, uniqueName: 'hr', displayName: 'HR', description: null, repository: 'acme/hr', isMain: false, installedHere: true, installs: [install(TENANT.tenantId)] },
    ],
  });
  api.on('GET', '/api/admin/environments/changes', ({ query }) =>
    query.get('solution') === HR ? [change('roles/Payroll', null, null, { System: false, Permissions: [] })] : []);
  api.on('POST', '/api/admin/environments/migrations', migration('m9', 'Payroll', []));
  await page.goto('/deployments?tab=solutions');

  await expect(page.getByText('acme/hr')).toBeVisible();
  await page.getByRole('button', { name: 'Open', exact: true }).nth(1).click();
  await expect(page.getByRole('combobox', { name: 'Solution' })).toHaveText('HR');
  await expect(page.getByText('Payroll')).toBeVisible();
  await page.getByLabel('Commit message').fill('Payroll');
  await page.getByRole('button', { name: /Commit/ }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/migrations').map((r) => r.body))
    .toEqual([{ name: 'Payroll', solution: HR }]);
});

test('a package is reviewed before it is imported: what it brings, drops and needs', async ({ page, api }) => {
  api.on('GET', '/api/admin/solutions', {
    preferred: null,
    solutions: [
      { id: TENANT.tenantId, uniqueName: 'main', displayName: 'Main', description: null, repository: 'acme/configuration', isMain: true, installedHere: true, installs: [] },
    ],
  });
  api.on('POST', '/api/admin/solutions/import/plan', {
    manifest: { id: 'p1', uniqueName: 'hr', displayName: 'HR', version: '1.1', requires: { plugins: [] } },
    solutionId: 's1', installed: '1.0',
    items: [{ kind: 'roles', key: 'hr-clerk', label: null, action: 'update' }],
    removed: [{ kind: 'roles', key: 'hr-lead', label: null, action: 'remove' }],
    blockers: [], variables: [{ name: 'COMPANY', secret: false }], linkReferences: [],
  });
  api.on('POST', '/api/admin/solutions/import', { jobId: 'j1' });
  await page.goto('/deployments?tab=solutions');

  await page.getByLabel('Import a solution package').setInputFiles({ name: 'hr-1.1.dcms.zip', mimeType: 'application/zip', buffer: Buffer.from('PK') });
  await page.getByRole('button', { name: 'Review' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByText('Upgrades version 1.0')).toBeVisible();
  await expect(dialog.getByText('roles: hr-lead')).toBeVisible();
  const go = dialog.getByRole('button', { name: 'Import', exact: true });
  await expect(go).toBeDisabled();
  await dialog.getByLabel('Value for COMPANY').fill('Acme');
  await dialog.getByText('Remove them, with any data they hold').click();
  await go.click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/solutions/import').map((r) => (r.body as { source: unknown }).source)).toEqual([{ uploadId: 'u1' }]);
});
