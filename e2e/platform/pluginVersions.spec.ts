import { platformTest as test, expect } from '../fixtures/test';

/** Plugin versions (ADR 0047): each release with its support end, which an operator can move. */

test('an older major shows when its support ends, and a new date is saved', async ({ page, api }) => {
  await page.goto('/plugin-versions');
  await expect(page.getByRole('heading', { name: 'forms' })).toBeVisible();
  await expect(page.getByText(/supported until/)).toBeVisible();

  await page.getByLabel('Support ends for forms 1.4.0').fill('2027-06-01');
  await page.getByRole('button', { name: 'Save' }).nth(1).click();

  await expect(page.getByText('Support date saved.')).toBeVisible();
  expect(api.requestsTo('PUT', '/api/platform/plugins/releases/forms/1.4.0/support').map((r) => r.body)).toEqual([
    { endsAt: '2027-06-01T00:00:00.000Z' },
  ]);
});
