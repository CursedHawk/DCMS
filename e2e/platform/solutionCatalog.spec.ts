import { platformTest as test, expect } from '../fixtures/test';
import * as data from '../fixtures/data';

/** ADR 0045 part 2: a version a workspace keeps is published to the catalogue as it is, by a job. */

test('a workspace’s kept version is published to the catalogue, notes and all', async ({ page, api }) => {
  api.on('GET', `/api/platform/solutions/workspaces/${data.TENANT.tenantId}`, [
    { solutionId: 's1', uniqueName: 'hr', displayName: 'HR', version: '1.2', notes: 'Adds the payroll clerk role.', source: 'made', createdAt: '2026-12-10T09:00:00Z' },
  ]);
  api.on('POST', '/api/platform/solutions/from-workspace', { jobId: 'j1' });
  api.on('GET', '/api/platform/jobs/j1', { job: { id: 'j1', kind: 'solutions.catalog-publish', status: 'Succeeded' }, children: [] });
  await page.goto('/tenants');

  await page.getByRole('combobox', { name: 'Workspace' }).click();
  await page.getByRole('option', { name: data.TENANT.name }).click();
  await page.getByRole('combobox', { name: 'Version' }).click();
  await page.getByRole('option', { name: 'HR 1.2' }).click();
  await expect(page.getByText('Adds the payroll clerk role.')).toBeVisible();
  await page.getByRole('form', { name: 'Publish a workspace’s version' }).getByRole('button', { name: 'Publish' }).click();

  await expect.poll(() => api.requestsTo('POST', '/api/platform/solutions/from-workspace').length).toBe(1);
  await expect(page.getByRole('status').filter({ hasText: 'Published.' })).toBeVisible();
  expect(api.requestsTo('POST', '/api/platform/solutions/from-workspace').map((r) => r.body)).toEqual([
    { tenantId: data.TENANT.tenantId, solution: 's1', version: '1.2' },
  ]);
});
