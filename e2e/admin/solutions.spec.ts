import { test, expect } from '../fixtures/test';
import { TENANT } from '../fixtures/data';

/**
 * Solutions (ADR 0026, 0028, 0045): the list, and one solution's page -- its changes committed, a
 * pending deployment reviewed change by change with conflicts decided before Deploy is possible,
 * its history rolled back or withdrawn, its versions, and a package reviewed before it is imported.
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
  await page.goto('/solutions/main?tab=deploy');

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
  await page.goto('/solutions/main?tab=changes');

  await expect(page.getByRole('heading', { name: 'Main', level: 1 })).toBeVisible();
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
  await page.goto('/solutions/main?tab=changes');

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
  await page.goto('/solutions/main?tab=changes');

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
  await page.goto('/solutions/main?tab=deploy');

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
  await page.goto('/solutions/main?tab=deploy');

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
  await page.goto('/solutions/main?tab=deploy');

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
  await page.goto('/solutions/main?tab=history');

  await page.getByRole('button', { name: 'Roll back' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByText('Roll back Add editors?')).toBeVisible();
  await dialog.getByRole('button', { name: 'Roll back' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/migrations/m1/rollback').length).toBe(1);
});

test('a migration cut here is withdrawn, never rolled back over this environment’s own work', async ({ page, api }) => {
  api.on('GET', '/api/admin/environments/migrations', [{ ...migration('m1', 'Add editors', [change('roles/Editors', null, null, { Permissions: [] })]), cutHere: true }]);
  api.on('POST', '/api/admin/environments/migrations/:id/withdraw', { jobId: 'j-withdraw' });
  await page.goto('/solutions/main?tab=history');

  await expect(page.getByRole('button', { name: 'Roll back' })).toHaveCount(0);
  await page.getByRole('button', { name: 'Withdraw' }).click();
  const dialog = page.getByRole('alertdialog').or(page.getByRole('dialog'));
  await expect(dialog).toContainText('Nothing in this environment changes.');
  await dialog.getByRole('button', { name: 'Withdraw' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/migrations/m1/withdraw').length).toBe(1);
});

test('a solution opens from the list, with its own changes and commit', async ({ page, api }) => {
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
  api.on('POST', '/api/admin/environments/migrations', { jobId: 'j-commit' });
  await page.goto('/solutions');

  await page.getByRole('link', { name: 'HR' }).click();
  await expect(page).toHaveURL(new RegExp(`/solutions/${HR}`));
  await expect(page.getByText('acme/hr')).toBeVisible();
  await page.getByRole('tab', { name: /Changes/ }).click();
  await expect(page.getByText('Payroll')).toBeVisible();
  await page.getByLabel('Commit message').fill('Payroll');
  await page.getByRole('button', { name: /Commit/ }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/migrations').map((r) => r.body))
    .toEqual([{ name: 'Payroll', solution: HR }]);
});

test('a package is imported step by step: what it brings, drops and needs', async ({ page, api }) => {
  api.on('POST', '/api/admin/solutions/import/plan', {
    manifest: { id: 'p1', uniqueName: 'hr', displayName: 'HR', version: '1.1', requires: { plugins: [] } },
    solutionId: 's1', installed: '1.0',
    items: [
      { kind: 'roles', key: 'hr-clerk', label: null, action: 'update', current: { Permissions: ['content:read'] }, value: { Permissions: ['media:read'] }, localEdit: true, choices: ['take', 'keep'] },
      { kind: 'roles', key: 'hr-viewer', label: null, action: 'update', current: { Permissions: [] }, value: { Permissions: ['content:read'] } },
    ],
    removed: [{ kind: 'roles', key: 'hr-lead', label: null, action: 'remove' }],
    blockers: [], variables: [{ name: 'COMPANY', secret: false, description: 'Shown on payslips', default: 'Acme' }], linkReferences: [], offers: [],
  });
  api.on('POST', '/api/admin/solutions/import', { jobId: 'j1' });
  await page.goto('/solutions');

  await page.getByRole('button', { name: 'Import package' }).click();
  const sheet = page.getByRole('dialog');
  await sheet.getByLabel('Import a solution package').setInputFiles({ name: 'hr-1.1.dcms.zip', mimeType: 'application/zip', buffer: Buffer.from('PK') });
  await expect(sheet.getByText('Package: hr-1.1.dcms.zip')).toBeVisible();
  await sheet.getByRole('button', { name: 'Next' }).click();
  await sheet.getByRole('button', { name: 'Next' }).click();

  await expect(sheet.getByText('Upgrades HR from 1.0 to 1.1 in production.')).toBeVisible();
  // ADR 0048: edited here and changed by the package too: shown open, and someone says which wins.
  await expect(sheet.getByText('Needs your decision (1)')).toBeVisible();
  await expect(sheet.getByText('edited here')).toBeVisible();
  await expect(sheet.getByText('Permissions').first()).toBeVisible();
  await expect(sheet.getByRole('button', { name: 'Next' })).toBeDisabled();
  await sheet.getByRole('radio', { name: "Keep what's here" }).click();
  // The rest only changes: it opens on request.
  await sheet.getByText('hr-viewer').click();
  await sheet.getByRole('button', { name: 'Next' }).click();

  // The makers' description and default.
  await expect(sheet.getByText('Shown on payslips')).toBeVisible();
  await expect(sheet.getByLabel('Value for COMPANY')).toHaveValue('Acme');
  await sheet.getByRole('button', { name: 'Next' }).click();

  const go = sheet.getByRole('button', { name: 'Import', exact: true });
  await expect(go).toBeDisabled();
  await sheet.getByText('Remove them, with any data they hold').click();
  await go.click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/solutions/import').map((r) => r.body)).toEqual([{
    source: { uploadId: 'u1' }, environment: TENANT.tenantId,
    choices: { managed: true, variables: { COMPANY: 'Acme' }, linkReferences: {}, confirmRemovals: true, renames: {}, decisions: { 'roles/hr-clerk': 'keep' } },
  }]);
});

test('a clash with another solution is renamed in the wizard, and the plan is read again', async ({ page, api }) => {
  const plan = (renamed: boolean) => ({
    manifest: { id: 'p1', uniqueName: 'hr', displayName: 'HR', version: '1.0', requires: { plugins: [] }, publisher: { uniqueName: 'acme', displayName: 'Acme', prefix: 'acme' } },
    solutionId: null, installed: null,
    items: [renamed
      ? { kind: 'roles', key: 'acme-Editors', label: null, action: 'add', renamedFrom: 'Editors' }
      : { kind: 'roles', key: 'Editors', label: null, action: 'blocked', renamable: true, current: { Permissions: [] }, value: { Permissions: [] }, choices: ['rename', 'skip'] }],
    removed: [], blockers: [],
    variables: [], linkReferences: [], offers: [],
  });
  api.on('POST', '/api/admin/solutions/import/plan', ({ body }) => plan(!!(body as { choices?: { renames?: unknown } }).choices?.renames));
  api.on('POST', '/api/admin/solutions/import', { jobId: 'j1' });
  await page.goto('/solutions');

  await page.getByRole('button', { name: 'Import package' }).click();
  const sheet = page.getByRole('dialog');
  await sheet.getByLabel('Import a solution package').setInputFiles({ name: 'hr.zip', mimeType: 'application/zip', buffer: Buffer.from('PK') });
  await sheet.getByRole('button', { name: 'Next' }).click();
  await sheet.getByRole('button', { name: 'Next' }).click();

  await expect(sheet.getByRole('button', { name: 'Next' })).toBeDisabled();
  // The publisher's prefix is offered first.
  await expect(sheet.getByLabel('Put it in as')).toHaveValue('acme-Editors');
  await sheet.getByRole('button', { name: 'Rename' }).click();
  await expect(sheet.getByText('renamed from Editors')).toBeVisible();
  // Nothing to fill in: straight to the last look.
  await sheet.getByRole('button', { name: 'Next' }).click();
  await expect(sheet.getByText('1 item goes in under a new key.')).toBeVisible();
  await sheet.getByRole('button', { name: 'Import', exact: true }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/solutions/import').map((r) => (r.body as { choices: { renames: unknown } }).choices.renames))
    .toEqual([{ 'roles/Editors': 'acme-Editors' }]);
});

test('an app setting that does not fit is asked for, and checked by planning again', async ({ page, api }) => {
  api.on('POST', '/api/admin/solutions/import/plan', ({ body }) => {
    const given = (body as { choices?: { settings?: Record<string, Record<string, string>> } }).choices?.settings?.['plugins/news']?.['/postsPerPage'];
    const message = given ? `${given} should be at most 100` : 'Expected a value';
    return {
      manifest: { id: 'p1', uniqueName: 'news', displayName: 'News', version: '1.0', requires: { plugins: [] } },
      solutionId: null, installed: null,
      items: [{ kind: 'plugins', key: 'news', label: 'News', action: 'add', settings: given === '20' ? null : [{ pointer: '/postsPerPage', message }] }],
      removed: [], blockers: [], variables: [], linkReferences: [], offers: [],
      warnings: [{ key: 'environments.warnings.prefixShared', detail: 'acme: Ajax' }],
    };
  });
  api.on('POST', '/api/admin/solutions/import', { jobId: 'j1' });
  await page.goto('/solutions');
  await page.getByRole('button', { name: 'Import package' }).click();
  const sheet = page.getByRole('dialog');
  await sheet.getByLabel('Import a solution package').setInputFiles({ name: 'news.zip', mimeType: 'application/zip', buffer: Buffer.from('PK') });
  await sheet.getByRole('button', { name: 'Next' }).click();
  await sheet.getByRole('button', { name: 'Next' }).click();

  await expect(sheet.getByText('Another publisher here uses the same prefix (acme: Ajax)')).toBeVisible();
  await expect(sheet.getByText('Needs your decision (1)')).toBeVisible();
  await expect(sheet.getByText('News', { exact: true })).toHaveCount(1);
  await expect(sheet.getByRole('button', { name: 'Next' })).toBeDisabled();
  await expect(sheet.getByRole('button', { name: 'Check these values' })).toBeDisabled();
  await sheet.getByLabel('postsPerPage').fill('500');
  await sheet.getByRole('button', { name: 'Check these values' }).click();
  await expect(sheet.getByText('500 should be at most 100')).toBeVisible();
  await expect(sheet.getByRole('button', { name: 'Next' })).toBeDisabled();
  await sheet.getByLabel('postsPerPage').fill('20');
  await sheet.getByRole('button', { name: 'Check these values' }).click();
  await expect(sheet.getByRole('button', { name: 'Check these values' })).toHaveCount(0);
  await sheet.getByRole('button', { name: 'Next' }).click();
  await sheet.getByRole('button', { name: 'Import', exact: true }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/solutions/import').map((r) => (r.body as { choices: { settings: unknown } }).choices.settings))
    .toEqual([{ 'plugins/news': { '/postsPerPage': '20' } }]);
});

test('what was decided for one environment is asked again for another', async ({ page, api }) => {
  let plans = 0;
  api.on('POST', '/api/admin/solutions/import/plan', () => {
    plans++;
    return {
      manifest: { id: 'p1', uniqueName: 'hr', displayName: 'HR', version: '1.0', requires: { plugins: [] } },
      solutionId: null, installed: null,
      items: [{ kind: 'roles', key: 'Editors', label: null, action: 'takeOver', current: { Permissions: [] }, value: { Permissions: ['media:read'] }, choices: ['take', 'keep'] }],
      removed: [], blockers: [], variables: [], linkReferences: [], offers: [],
    };
  });
  await page.goto('/solutions');
  await page.getByRole('button', { name: 'Import package' }).click();
  const sheet = page.getByRole('dialog');
  await sheet.getByLabel('Import a solution package').setInputFiles({ name: 'hr.zip', mimeType: 'application/zip', buffer: Buffer.from('PK') });
  await sheet.getByRole('button', { name: 'Next' }).click();
  await sheet.getByRole('button', { name: 'Next' }).click();
  await sheet.getByRole('radio', { name: "Use the package's" }).click();
  await expect(sheet.getByRole('button', { name: 'Next' })).toBeEnabled();

  await sheet.getByRole('button', { name: 'Back' }).click();
  await sheet.getByText('development', { exact: true }).click();
  await sheet.getByRole('button', { name: 'Next' }).click();
  await expect.poll(() => plans).toBe(2);
  await expect(sheet.getByRole('radio', { name: "Use the package's" })).toHaveAttribute('aria-checked', 'false');
  await expect(sheet.getByRole('button', { name: 'Next' })).toBeDisabled();
});

test('the old Deployments address opens Main', async ({ page }) => {
  await page.goto('/deployments?tab=history');
  await expect(page).toHaveURL(/\/solutions\/main\?tab=history$/);
  await expect(page.getByRole('heading', { name: 'Main', level: 1 })).toBeVisible();
});

test('a version is made from an environment, numbered after the latest, and deploys from its own tab', async ({ page, api }) => {
  const HR = 'bbbbbbbb-0000-0000-0000-0000000000a1';
  const install = (environmentId: string, version: string | null) => ({
    environmentId, branch: environmentId === DEV ? 'development' : 'production', headCommit: 'abc', promotesFrom: [], requiredApprovals: 0,
    branchSources: null, autoDeployFrom: null, version, managed: false,
  });
  api.on('GET', '/api/admin/solutions', {
    preferred: null,
    solutions: [
      { id: TENANT.tenantId, uniqueName: 'main', displayName: 'Main', description: null, repository: 'acme/configuration', isMain: true, installedHere: true, installs: [] },
      { id: HR, uniqueName: 'hr', displayName: 'HR', description: null, repository: 'acme/hr', isMain: false, installedHere: true,
        installs: [install(DEV, '1.2.0'), install(TENANT.tenantId, '1.1.0')] },
    ],
  });
  const version = (v: string, installedIn: string[]) => ({
    version: v, commit: 'c'.repeat(40), notes: `Notes ${v}`, source: 'made', madeIn: DEV, package: true, size: 2048, sha256: null,
    createdBy: 'dev@acme.test', createdAt: `2026-12-0${v.split('.')[1]}T10:00:00Z`, installedIn,
  });
  api.on('GET', '/api/admin/solutions/:id/versions', [version('1.1.0', [TENANT.tenantId]), version('1.2.0', [DEV])]);
  api.on('POST', '/api/admin/solutions/:id/versions', { jobId: 'j-version' });
  api.on('GET', '/api/admin/environments/pending', [{ migration: migration('m7', 'Payroll v2', []), changes: [change('roles/Payroll', 'apply', null, { Permissions: [] })] }]);
  api.on('POST', '/api/admin/environments/pending/apply', { jobId: 'j-apply' });
  await page.goto(`/solutions/${HR}?tab=versions`);

  // Newest first; the one production lacks deploys from here.
  await expect(page.getByRole('heading', { name: 'v1.2.0' })).toBeVisible();
  await page.getByRole('button', { name: 'Deploy into production' }).click();
  await expect.poll(() => api.requestsTo('GET', '/api/admin/environments/pending').map((r) => r.query.get('version'))).toContain('1.2.0');
  await page.getByRole('button', { name: 'Deploy', exact: true }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/environments/pending/apply').map((r) => r.body))
    .toEqual([{ version: '1.2.0', upTo: 'm7', resolutions: {}, solution: HR }]);

  await page.getByRole('button', { name: 'Create version' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByLabel('Version number')).toHaveValue('1.3.0');
  await dialog.getByRole('button', { name: /Major/ }).click();
  await dialog.getByLabel('Release notes').fill('Payroll rework');
  await dialog.getByRole('button', { name: 'Create version' }).click();
  await expect.poll(() => api.requestsTo('POST', `/api/admin/solutions/${HR}/versions`).map((r) => r.body))
    .toEqual([{ version: '2.0.0', notes: 'Payroll rework', environment: TENANT.tenantId }]);
});

test('a change starts as a branch with its own preview, opened from the branch list', async ({ page, api }) => {
  const HR = 'bbbbbbbb-0000-0000-0000-0000000000a1';
  api.on('GET', '/api/admin/solutions', {
    preferred: null,
    solutions: [
      { id: TENANT.tenantId, uniqueName: 'main', displayName: 'Main', description: null, repository: 'acme/configuration', isMain: true, installedHere: true, installs: [] },
      {
        id: HR, uniqueName: 'hr', displayName: 'HR', description: null, repository: 'acme/hr', isMain: false, installedHere: true,
        installs: [{ environmentId: TENANT.tenantId, branch: 'production', headCommit: 'abc', promotesFrom: [], requiredApprovals: 0, branchSources: null, autoDeployFrom: null, version: null, managed: false }],
      },
    ],
  });
  api.on('GET', '/api/admin/environments/branches', [
    { name: 'feature/pay', head: 'c'.repeat(40), environment: null, check: 'success', deploysHere: false, autoDeploys: false, preview: 'pv-hr-feature-pay-1a2b3c' },
  ]);
  api.on('POST', `/api/admin/solutions/${HR}/changes`, { jobId: 'j-change' });
  await page.goto(`/solutions/${HR}?tab=branches`);

  await expect(page.getByRole('button', { name: 'Open preview' })).toBeVisible();
  await page.getByRole('button', { name: 'Start a change' }).click();
  const dialog = page.getByRole('dialog');
  const create = dialog.getByRole('button', { name: 'Create branch' });
  await dialog.getByLabel('Branch name').fill('preview/x');
  await expect(create).toBeDisabled();
  await dialog.getByLabel('Branch name').fill('feature/payroll');
  await create.click();
  await expect.poll(() => api.requestsTo('POST', `/api/admin/solutions/${HR}/changes`).map((r) => r.body))
    .toEqual([{ environment: TENANT.tenantId, branch: 'feature/payroll', preview: true }]);
});

test('the (i) beside the title says what solutions are, guides through them and hands over to the page tour', async ({ page, api }) => {
  api.on('GET', '/api/admin/solutions', {
    preferred: null,
    solutions: [
      { id: TENANT.tenantId, uniqueName: 'main', displayName: 'Main', description: null, repository: 'acme/configuration', isMain: true, installedHere: true, installs: [] },
    ],
  });
  await page.goto('/solutions');
  await expect(page.getByRole('heading', { name: 'Solutions', exact: true, level: 1 })).toBeVisible();

  const info = page.getByRole('button', { name: 'How solutions work' });
  await info.hover();
  await expect(page.getByRole('tooltip')).toContainText('from development to production');
  await info.click();

  const guide = page.getByRole('dialog', { name: 'What is a solution?' });
  await expect(guide.getByText('1 of 11')).toBeVisible();
  await guide.getByRole('button', { name: 'Next' }).click();
  await expect(page.getByRole('dialog', { name: 'Main and your own solutions' })).toBeVisible();
  await page.keyboard.press('ArrowRight');
  const pipeline = page.getByRole('dialog', { name: 'Environments and pipelines' });
  await expect(pipeline.getByText("You do this on a solution's Pipeline tab.")).toBeVisible();
  // Any chapter is one click away.
  await pipeline.getByRole('button', { name: "You're ready" }).click();
  const ready = page.getByRole('dialog', { name: "You're ready" });
  await expect(ready.getByText('11 of 11')).toBeVisible();

  await ready.getByRole('button', { name: 'Show me around this page' }).click();
  const tour = page.getByRole('dialog', { name: 'Page tour' });
  await expect(tour.getByText('Your solutions')).toBeVisible();
  await tour.getByRole('button', { name: 'Next' }).click();
  await expect(tour.getByText('New solution')).toBeVisible();
});

test('a clash can be left out instead, and what is here outside any solution is kept or taken', async ({ page, api }) => {
  api.on('POST', '/api/admin/solutions/import/plan', {
    manifest: { id: 'p1', uniqueName: 'hr', displayName: 'HR', version: '1.0', requires: { plugins: [] } },
    solutionId: null, installed: null,
    items: [
      { kind: 'roles', key: 'Editors', label: null, action: 'blocked', renamable: false, current: { Permissions: [] }, value: { Permissions: [] }, choices: ['skip'] },
      { kind: 'roles', key: 'hr-clerk', label: null, action: 'takeOver', current: { Permissions: [] }, value: { Permissions: ['content:read'] }, choices: ['take', 'keep'] },
    ],
    removed: [], blockers: [], variables: [], linkReferences: [], offers: [],
  });
  api.on('POST', '/api/admin/solutions/import', { jobId: 'j1' });
  await page.goto('/solutions');

  await page.getByRole('button', { name: 'Import package' }).click();
  const sheet = page.getByRole('dialog');
  await sheet.getByLabel('Import a solution package').setInputFiles({ name: 'hr.zip', mimeType: 'application/zip', buffer: Buffer.from('PK') });
  await sheet.getByRole('button', { name: 'Next' }).click();
  await sheet.getByRole('button', { name: 'Next' }).click();

  await expect(sheet.getByText('Needs your decision (2)')).toBeVisible();
  await sheet.getByRole('button', { name: 'Leave it out' }).click();
  await expect(sheet.getByRole('button', { name: 'Next' })).toBeDisabled();
  await sheet.getByRole('radio', { name: "Use the package's" }).click();
  await sheet.getByRole('button', { name: 'Next' }).click();
  await sheet.getByRole('button', { name: 'Import', exact: true }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/solutions/import').map((r) => (r.body as { choices: { decisions: unknown } }).choices.decisions))
    .toEqual([{ 'roles/Editors': 'skip', 'roles/hr-clerk': 'take' }]);
});

test('an environment is exported as a new solution with the items it holds itself', async ({ page, api }) => {
  api.on('GET', '/api/admin/solutions/:id/items', [
    { id: 'i1', kind: 'roles', key: 'hr-clerk', label: 'hr-clerk' },
    { id: 'i2', kind: 'roles', key: 'auditor', label: 'auditor' },
  ]);
  api.on('POST', '/api/admin/solutions/export-environment', { jobId: 'j-export', id: 'new-solution' });
  await page.goto('/solutions');

  // ADR 0048: one step from what production holds to a package another workspace can install.
  await page.getByRole('button', { name: 'Export environment' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByRole('heading', { name: 'Export production as a solution' })).toBeVisible();
  await dialog.getByLabel('Display name').fill('HR');
  await expect(dialog.getByText('Items (2 of 2)')).toBeVisible();
  await dialog.getByRole('checkbox').nth(1).uncheck();
  await dialog.getByRole('button', { name: 'Export', exact: true }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/solutions/export-environment').map((r) => r.body)).toEqual([{
    uniqueName: 'hr', displayName: 'HR', publisherId: null, environment: TENANT.tenantId, items: ['roles/hr-clerk'], version: '1.0.0',
  }]);
});
