import { platformTest as test, expect, data } from '../fixtures/test';

/** A tenant's limits (ADR 0042): defaults until overridden, the whole set saved at once. */
const url = `/tenants/${data.TENANT.tenantId}?tab=limits`;
const limitsPut = `/api/platform/tenants/${data.TENANT.tenantId}/limits`;

test('defaults, overrides and use are each shown', async ({ page }) => {
  await page.goto(url);
  await expect(page.getByLabel('Tokens per day', { exact: true })).toHaveAttribute('placeholder', '5,000,000 (default)');
  await expect(page.getByLabel('Environments', { exact: true })).toHaveValue('3');
  await expect(page.getByText('2 used of 3.')).toBeVisible();
  await expect(page.getByLabel('Sites', { exact: true })).toHaveAttribute('placeholder', 'No limit (default)');
});

test('an override is saved, and a reset sends it back to the default', async ({ page, api }) => {
  await page.goto(url);
  await page.getByLabel('Tokens per day', { exact: true }).fill('250000');
  await page.getByRole('button', { name: 'Reset Environments to the default' }).click();
  await page.getByRole('button', { name: 'Save limits' }).click();

  await expect(page.getByText(/Limits saved/)).toBeVisible();
  expect(api.requestsTo('PUT', limitsPut).map((r) => r.body)).toEqual([
    { overrides: { 'ai.tokensPerDay': 250000, 'workspace.environments': null, 'workspace.sites': null } },
  ]);
});

test('a value outside the range cannot be saved', async ({ page }) => {
  await page.goto(url);
  await page.getByLabel('Environments', { exact: true }).fill('0');
  await expect(page.getByLabel('Environments', { exact: true })).toHaveAttribute('aria-invalid', 'true');
  await expect(page.getByRole('button', { name: 'Save limits' })).toBeDisabled();
});

test.describe('an operator who may only read tenants', () => {
  test.use({ grants: ['platform:tenants:read'] });

  test('sees the limits and changes none', async ({ page }) => {
    await page.goto(url);
    await expect(page.getByLabel('Environments', { exact: true })).toBeDisabled();
    await expect(page.getByRole('button', { name: 'Save limits' })).toHaveCount(0);
  });
});
