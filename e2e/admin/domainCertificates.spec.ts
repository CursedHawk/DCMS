import { test, expect } from '../fixtures/test';

/**
 * #696: a provided address has no certificate of its own, because the platform wildcard serves
 * it. The page says so, with that certificate's dates, instead of "No certificate yet".
 */
test('a provided address shows the platform certificate that covers it', async ({ page, api }) => {
  api
    .on('GET', '/api/admin/domains', [
      {
        id: 'd1', hostname: 'acme.dcms.highgeek.eu', verified: true, isPrimary: true, managed: true, siteId: null,
        branch: null, siteName: null, txtRecord: '_dcms-verify.acme.dcms.highgeek.eu', txtValue: 'dcms-managed',
      },
    ])
    .on('GET', '/api/admin/domains/certificates', [
      {
        hostname: 'acme.dcms.highgeek.eu', source: 'platform', coveredBy: '*.dcms.highgeek.eu', issuer: "Let's Encrypt R11",
        notBefore: '2026-11-01T00:00:00Z', notAfter: '2027-01-30T00:00:00Z', renewedAt: null, reissueRequested: false,
        lastError: null, lastAttemptAt: null, consecutiveFailures: 0, expired: false, daysRemaining: 58,
      },
    ]);

  await page.goto('/settings/domains');
  await expect(page.getByText('Covered by *.dcms.highgeek.eu')).toBeVisible();
  await expect(page.getByText('No certificate yet')).toHaveCount(0);
  // The platform's to renew, and not this domain's to remove.
  await expect(page.getByRole('button', { name: 'Reissue now' })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Remove uploaded certificate' })).toHaveCount(0);
});
