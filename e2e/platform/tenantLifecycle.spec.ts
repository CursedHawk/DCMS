import { platformTest as test, expect } from '../fixtures/test';
import * as data from '../fixtures/data';

/** A workspace's lifecycle from the console (ADR 0043): create with an invited owner, rename, transfer, delete, restore. */

const tenantPage = `/tenants/${data.TENANT.tenantId}`;

test('a workspace is created with its owner invited, and the link shown', async ({ page, api }) => {
  await page.goto('/tenants');
  await page.getByRole('button', { name: 'Create workspace' }).click();
  const form = page.getByRole('dialog');
  await form.getByLabel('Name').fill('Initech');
  await form.getByLabel('Slug').fill('Initech Corp');
  await expect(form.getByRole('button', { name: 'Create', exact: true })).toBeDisabled();
  await form.getByLabel('Slug').fill('initech');
  await form.getByLabel('Owner’s email').fill('boss@initech.example');
  await form.getByRole('button', { name: 'Create', exact: true }).click();

  await expect(page.getByText('https://admin.example.test/invite/accept?token=t0k3n')).toBeVisible();
  expect(api.requestsTo('POST', '/api/platform/tenants').map((r) => r.body)).toEqual([
    { name: 'Initech', slug: 'initech', ownerEmail: 'boss@initech.example' },
  ]);
});

test('rename and transfer to a member', async ({ page, api }) => {
  await page.goto(tenantPage);
  await page.getByRole('button', { name: 'Rename' }).click();
  await page.getByLabel('Name', { exact: true }).fill('Acme Works');
  await page.getByRole('dialog').getByRole('button', { name: 'Rename' }).click();
  await expect(page.getByText('Renamed')).toBeVisible();

  await page.getByRole('button', { name: 'Transfer' }).click();
  await page.getByLabel('New owner').click();
  await page.getByRole('option', { name: 'editor@acme.example' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Transfer' }).click();
  await expect(page.getByText('editor@acme.example now owns acme')).toBeVisible();

  expect(api.requestsTo('PATCH', `/api/platform/tenants/${data.TENANT.tenantId}`).map((r) => r.body)).toEqual([{ name: 'Acme Works' }]);
  expect(api.requestsTo('POST', `/api/platform/tenants/${data.TENANT.tenantId}/transfer`).map((r) => r.body)).toEqual([
    { userId: '11111111-0000-0000-0000-000000000002' },
  ]);
});

test('delete asks for the slug and says when the purge comes', async ({ page, api }) => {
  await page.goto(tenantPage);
  await page.getByRole('button', { name: 'Delete', exact: true }).click();
  await page.getByRole('dialog').getByRole('textbox').fill('acme');
  await page.getByRole('button', { name: 'Delete workspace' }).click();
  await expect(page.getByText(/acme is deleted; it will be purged on/)).toBeVisible();
  expect(api.requestsTo('POST', `/api/platform/tenants/${data.TENANT.tenantId}/schedule-deletion`)).toHaveLength(1);
});

test('a deleted workspace shows its purge date and can be restored, not resumed', async ({ page, api }) => {
  const deleted = { ...data.PLATFORM_TENANTS[0], status: 'Suspended', deletionScheduledAt: '2026-12-04T09:00:00Z', purgeAt: '2027-01-03T09:00:00Z' };
  api.on('GET', `/api/platform/tenants/${data.TENANT.tenantId}`, data.platformTenantDetail(deleted));
  await page.goto(tenantPage);

  await expect(page.getByText(/Deleted · purges/)).toBeVisible();
  await expect(page.getByRole('button', { name: 'Resume' })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Rename' })).toHaveCount(0);
  await page.getByRole('button', { name: 'Restore' }).click();
  await expect(page.getByText(/will not be purged/)).toBeVisible();
  expect(api.requestsTo('POST', `/api/platform/tenants/${data.TENANT.tenantId}/restore`)).toHaveLength(1);
});

test.describe('an operator who may only read tenants', () => {
  test.use({ grants: ['platform:tenants:read'] });

  test('sees no lifecycle actions', async ({ page }) => {
    await page.goto('/tenants');
    await expect(page.getByRole('heading', { name: 'Tenants' })).toBeVisible();
    await expect(page.getByRole('button', { name: 'Create workspace' })).toHaveCount(0);
    await page.goto(tenantPage);
    await expect(page.getByRole('heading', { name: 'Acme Studio' })).toBeVisible();
    for (const name of ['Rename', 'Transfer', 'Delete', 'Restore']) {
      await expect(page.getByRole('button', { name, exact: true })).toHaveCount(0);
    }
  });
});

test.describe('an operator who may write tenants but not decide their lifecycle', () => {
  test.use({ grants: ['platform:tenants:read', 'platform:tenants:write'] });

  test('may rename, but not create, transfer or delete', async ({ page }) => {
    await page.goto('/tenants');
    await expect(page.getByRole('heading', { name: 'Tenants' })).toBeVisible();
    await expect(page.getByRole('button', { name: 'Create workspace' })).toHaveCount(0);
    await page.goto(tenantPage);
    await expect(page.getByRole('button', { name: 'Rename', exact: true })).toBeVisible();
    for (const name of ['Transfer', 'Delete']) {
      await expect(page.getByRole('button', { name, exact: true })).toHaveCount(0);
    }
  });
});
