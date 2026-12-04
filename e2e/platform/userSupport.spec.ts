import { platformTest as test, expect } from '../fixtures/test';
import * as data from '../fixtures/data';

/** Support for one account (ADR 0043): a reset email sent for them, and every session ended. */

const ID = '00000000-0000-4000-8000-000000000001';
const EMAIL = 'ada@example.test';

test.use({ grants: [...data.PLATFORM_PERMISSIONS, 'platform:users:write'] });

test.beforeEach(({ api }) => {
  api
    .on('GET', '/api/identity/users', {
      total: 1, page: 1, pageSize: 25,
      items: [{
        id: ID, email: EMAIL, displayName: 'Ada', emailConfirmed: true, createdAt: '2026-01-04T09:00:00Z',
        lockedOut: false, lockoutEnd: null, accessFailedCount: 0, forgejoUsername: null, hasGitPassword: false, roles: [],
      }],
    })
    .on('POST', '/api/identity/users/:id/password-reset', null)
    .on('POST', '/api/identity/users/:id/sign-out', null);
});

test('sends a password reset and signs an account out everywhere', async ({ page, api }) => {
  await page.goto('/users');
  await page.getByRole('button', { name: 'Send password reset' }).click();
  await expect(page.getByText(`Password reset sent to ${EMAIL}`)).toBeVisible();
  await page.getByRole('button', { name: 'Sign out everywhere' }).click();
  await expect(page.getByText(`Signed ${EMAIL} out everywhere`)).toBeVisible();

  expect(api.requestsTo('POST', `/api/identity/users/${ID}/password-reset`)).toHaveLength(1);
  expect(api.requestsTo('POST', `/api/identity/users/${ID}/sign-out`)).toHaveLength(1);
});
