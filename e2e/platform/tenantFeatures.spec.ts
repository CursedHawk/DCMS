import { platformTest as test, expect } from '../fixtures/test';
import * as data from '../fixtures/data';

/** What one workspace may use (ADR 0043): overrides over the platform's defaults, saved whole. */

const featuresTab = `/tenants/${data.TENANT.tenantId}?tab=features`;

test('an override shows its choices; the rest follow the platform', async ({ page }) => {
  await page.goto(featuresTab);
  await expect(page.getByRole('heading', { name: 'Features' })).toBeVisible();
  await expect(page.getByRole('list', { name: 'Plugins not offered' }).getByLabel('Forms')).toBeChecked();
  await expect(page.getByLabel('Own domains: follow the platform')).toBeChecked();
  await expect(page.getByLabel('Own domains', { exact: true })).toHaveCount(0);
});

test('the whole set is saved, and says what it switched', async ({ page, api }) => {
  await page.goto(featuresTab);
  await page.getByRole('list', { name: 'Plugins not offered' }).getByLabel('Blog').check();
  await page.getByLabel('Own domains: follow the platform').uncheck();
  await page.getByLabel('Own domains', { exact: true }).uncheck();
  await page.getByRole('button', { name: 'Save features' }).click();

  await expect(page.getByText('1 app(s) switched off, 1 back on')).toBeVisible();
  expect(api.requestsTo('PUT', `/api/platform/tenants/${data.TENANT.tenantId}/features`).map((r) => r.body)).toEqual([
    { overrides: { 'plugins.denied': ['forms', 'blog'], 'domains.custom': false } },
  ]);
});

test.describe('an operator who may only read tenants', () => {
  test.use({ grants: ['platform:tenants:read'] });

  test('sees the features but cannot change them', async ({ page }) => {
    await page.goto(featuresTab);
    await expect(page.getByRole('heading', { name: 'Features' })).toBeVisible();
    await expect(page.getByRole('button', { name: 'Save features' })).toHaveCount(0);
    await expect(page.getByLabel('Own domains: follow the platform')).toBeDisabled();
  });
});
