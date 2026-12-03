import { platformTest as test, expect, data } from '../fixtures/test';

/**
 * A tenant's domains in the console (#696): what each serves and why not, its certificate or the
 * wildcard that covers it, the TXT record a pending one needs, and DNS as it answers now.
 */
const page_ = `/tenants/${data.TENANT.tenantId}?tab=domains`;
const row = (page: import('@playwright/test').Page, host: string) => page.getByRole('listitem').filter({ hasText: host });

test('each domain says whether it serves, and why not', async ({ page }) => {
  await page.goto(page_);
  await expect(row(page, 'acme.dcms.highgeek.eu')).toContainText('Serving');
  await expect(row(page, 'acme.dcms.highgeek.eu')).toContainText('covered by *.dcms.highgeek.eu');
  await expect(row(page, 'acme.dcms.highgeek.eu')).toContainText('Provided address');
  await expect(row(page, 'www.acme.example')).toContainText('Pending DNS');
  await expect(row(page, 'shop.acme.example')).toContainText('Certificate failing');
  // Staging's domain is not production's.
  await expect(page.getByText('staging.acme.example')).toHaveCount(0);
});

test('a pending domain shows its TXT record, and DNS is asked on demand', async ({ page, api }) => {
  await page.goto(page_);
  await row(page, 'www.acme.example').getByRole('button', { expanded: false }).click();
  await expect(page.getByText('_dcms-verify.www.acme.example').first()).toBeVisible();
  await expect(page.getByText('dcms-verify=0f1e2d3c').first()).toBeVisible();

  await page.getByRole('button', { name: 'Check DNS now' }).click();
  const answer = page.getByRole('definition').filter({ hasText: 'Points somewhere else' });
  await expect(answer).toBeVisible();
  await expect(page.getByText('203.0.113.9')).toBeVisible();
  expect(api.requestsTo('POST', `/api/platform/tenants/${data.TENANT.tenantId}/domains/dddddddd-0000-0000-0000-000000000002/dns-check`)).toHaveLength(1);
});

test('a failing certificate is asked for again', async ({ page, api }) => {
  await page.goto(page_);
  await row(page, 'shop.acme.example').getByRole('button', { expanded: false }).click();
  await expect(page.getByText('ACME challenge failed: connection refused')).toBeVisible();
  await page.getByRole('button', { name: 'Reissue certificate' }).click();
  await expect(page.getByText('A new certificate is on its way for shop.acme.example')).toBeVisible();
  expect(api.requestsTo('POST', `/api/platform/tenants/${data.TENANT.tenantId}/domains/dddddddd-0000-0000-0000-000000000003/certificate/reissue`)).toHaveLength(1);
});

test('a name the platform wildcard serves offers no reissue', async ({ page }) => {
  await page.goto(page_);
  await row(page, 'acme.dcms.highgeek.eu').getByRole('button', { expanded: false }).click();
  await expect(page.getByText('Served by the platform certificate for')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Reissue certificate' })).toHaveCount(0);
});

test('every environment at once, grouped', async ({ page }) => {
  await page.goto(page_);
  await page.getByRole('button', { name: 'All environments' }).click();
  await expect(page.getByRole('heading', { name: 'staging', level: 3 })).toBeVisible();
  await expect(row(page, 'staging.acme.example')).toContainText('Not serving: not linked to a site');
});

test.describe('an operator who may only read tenants', () => {
  test.use({ grants: ['platform:tenants:read'] });

  test('checks DNS, and reissues nothing', async ({ page }) => {
    await page.goto(page_);
    await row(page, 'shop.acme.example').getByRole('button', { expanded: false }).click();
    await expect(page.getByRole('button', { name: 'Check DNS now' })).toBeVisible();
    await expect(page.getByRole('button', { name: 'Reissue certificate' })).toHaveCount(0);
  });
});
