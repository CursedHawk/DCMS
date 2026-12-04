import { platformTest as test, expect } from '../fixtures/test';
import * as data from '../fixtures/data';

/** The platform's own settings (ADR 0043): defaults until overridden; only changes are sent. */

test('each setting shows its default or its override', async ({ page }) => {
  await page.goto('/settings');
  await expect(page.getByRole('heading', { name: 'Workspaces' })).toBeVisible();
  await expect(page.getByLabel('Deletion grace period', { exact: true })).toHaveValue('14');
  await expect(page.getByText(/Changed .* by ops@highgeek\.test/)).toBeVisible();
  await expect(page.getByLabel('Sign-up', { exact: true })).toContainText('Default (open)');
});

test('only what changed is saved, and a reset sends null', async ({ page, api }) => {
  await page.goto('/settings');
  await page.getByRole('button', { name: 'Reset Deletion grace period to the default' }).click();
  await page.getByLabel('Sign-up', { exact: true }).click();
  await page.getByRole('option', { name: 'invite' }).click();
  await page.getByRole('button', { name: 'Save (2)' }).click();

  await expect(page.getByText(/Settings saved/)).toBeVisible();
  expect(api.requestsTo('PUT', '/api/platform/settings').map((r) => r.body)).toEqual([
    { values: { 'tenants.deletionGraceDays': null, 'signup.mode': 'invite' } },
  ]);
});

test('a value outside the range cannot be saved', async ({ page }) => {
  await page.goto('/settings');
  await page.getByLabel('Deletion grace period', { exact: true }).fill('0');
  await expect(page.getByText('Between 1 and 365.')).toBeVisible();
  await expect(page.getByRole('button', { name: /^Save/ })).toBeDisabled();
});

test.describe('an operator without platform:settings:manage', () => {
  test.use({ grants: ['platform:tenants:read'] });

  test('has no Settings in the menu', async ({ page }) => {
    await page.goto('/tenants');
    await expect(page.getByRole('link', { name: 'Settings' })).toHaveCount(0);
  });
});

test('the console shows the announcement it set', async ({ page, api }) => {
  api.on('GET', '/api/platform/me', {
    userId: 'op', name: 'Ada Lovelace', email: 'ada@example.test', roles: ['SuperAdmin'], isSuperAdmin: true,
    permissions: data.PLATFORM_PERMISSIONS,
    notice: { message: 'Upgrade on Saturday.', level: 'info', maintenance: false, maintenanceMessage: '' },
  });
  await page.goto('/settings');
  await expect(page.getByRole('status').filter({ hasText: 'Upgrade on Saturday.' })).toBeVisible();
});
