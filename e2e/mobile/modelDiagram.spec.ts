import { test, expect } from '../fixtures/test';
import { mainOverflow } from '../fixtures/layout';
import { CRM_GRANTS, FakeModel, field, table } from '../fixtures/dynamicApps';

/** A Dynamic App's data model on a phone (docs/adr/0050): the list first, the diagram for who wants it. */

test.use({ grants: CRM_GRANTS });

const DEAL = 'aaaaaaaa-0000-0000-0000-000000000001';

test('opens as a list, and the diagram fits and works by tapping', async ({ page, api }) => {
  const model = new FakeModel({ tables: [table(DEAL, 'deals', 'Deal', [field('f1', 'title', 'Title')])] }).install(api);
  await page.goto('/apps/crm/configuration');
  await expect(page.getByRole('button', { name: 'List', exact: true })).toHaveAttribute('aria-pressed', 'true');
  await expect(page.getByRole('navigation', { name: 'Tables' })).toBeVisible();

  await page.getByRole('button', { name: 'Diagram', exact: true }).tap();
  const deal = page.getByTestId(`rf__node-${DEAL}`);
  await deal.getByText('Deal', { exact: true }).tap();
  expect(await mainOverflow(page)).toBeLessThanOrEqual(0);

  await page.getByRole('group', { name: 'Add to the diagram' }).getByRole('button', { name: 'Number', exact: true }).tap();
  const panel = page.getByRole('complementary', { name: 'Details' });
  await panel.getByLabel('Name', { exact: true }).fill('Amount');
  await panel.getByRole('button', { name: 'Save' }).tap();
  await expect(deal.getByText('Amount')).toBeVisible();
  expect(model.config.tables[0]!.fields).toHaveLength(2);
});
