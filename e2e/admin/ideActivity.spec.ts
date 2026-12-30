import { serveNpm } from '../fixtures/npm';
import { test, expect } from '../fixtures/test';
import { builderServer, SITE as VISUAL } from '../fixtures/visualSite';

/** The bar in the editors' bottom-right corner: what is loading, how far it is, and gone when it is done. */

const SITE = '66666666-6666-6666-6666-666666666666';
const FILES = { 'package.json': JSON.stringify({ name: 'site', private: true, dependencies: { one: '1.0.0', two: '1.0.0' } }), 'src/notes.ts': 'export {};\n' };

function gate() {
  let open = () => {};
  const opened = new Promise<void>((resolve) => (open = resolve));
  return { open, opened };
}

test('the code editor shows itself loading, then its packages, counted', async ({ page, api }) => {
  test.setTimeout(120_000);
  const [draft, second] = [gate(), gate()];
  const packages = await serveNpm(page, ['one', 'two'].map((name) => ({ name, version: '1.0.0', files: { 'index.d.ts': 'export {};\n' } })));
  await page.route('https://registry.npmjs.org/two/**', async (route) => {
    await second.opened;
    await route.fallback();
  });
  await page.route(/\/api\/admin\/sites\/[^/]+\/ide(\?|$)/, async (route) => {
    await draft.opened;
    await route.fallback();
  });
  api
    .on('GET', '/api/admin/sites/:id', { id: SITE, name: 'Shop', renderMode: 'ReactApp', activeBuildId: null, builds: [], environmentKey: SITE })
    .on('GET', '/api/admin/sites/:id/ide', { branch: 'main', baseSha: 'abc1234', version: 1, files: FILES, hashes: {} })
    .on('GET', '/api/admin/sites/:id/git/changes', [])
    .on('GET', '/api/admin/sites/:id/git/branches', [{ name: 'main', isDefault: true }])
    .on('GET', '/api/admin/sites/:id/git/history', [])
    .on('GET', '/api/admin/ai/conversations', [])
    .on('POST', '/api/admin/sites/:id/packages/installed', { packages });

  await page.setViewportSize({ width: 1600, height: 950 });
  await page.goto(`/sites/${SITE}`);
  const bar = page.getByTestId('activity');
  await expect(bar).toContainText('Loading the editor', { timeout: 60_000 });
  const corner = (await bar.boundingBox())!;
  expect(corner.x + corner.width).toBeGreaterThan(1570);
  expect(corner.y + corner.height).toBeGreaterThan(925);

  draft.open();
  await expect(bar).toContainText('Downloading packages', { timeout: 60_000 });
  await expect(bar).toContainText('1 / 2');
  await expect(bar.getByRole('progressbar', { name: 'Downloading packages' })).toHaveAttribute('aria-valuenow', '50');
  // Everything in progress, on a click.
  await bar.click();
  const all = page.getByRole('dialog', { name: 'In progress' });
  await expect(all).toContainText('Loading types');
  await expect(all).toContainText('Downloading packages');
  await page.keyboard.press('Escape');

  second.open();
  await expect(bar.filter({ hasText: 'Downloading packages' })).toHaveCount(0);
  // The preview has no entry file to build, so nothing is left to do.
  await expect(bar).toHaveCount(0, { timeout: 30_000 });
});

test('the visual builder shows it in the same corner', async ({ page, api }) => {
  const draft = gate();
  await page.route(/\/api\/admin\/sites\/[^/]+\/ide(\?|$)/, async (route) => {
    await draft.opened;
    await route.fallback();
  });
  builderServer(api);
  await page.setViewportSize({ width: 1600, height: 950 });
  await page.goto(`/sites/${VISUAL}`);
  const bar = page.getByTestId('activity');
  await expect(bar).toContainText('Loading the editor', { timeout: 60_000 });
  const corner = (await bar.boundingBox())!;
  expect(corner.x + corner.width).toBeGreaterThan(1570);
  draft.open();
  await expect(page.locator('iframe.gjs-frame')).toBeVisible({ timeout: 60_000 });
  await expect(bar.filter({ hasText: 'Loading the editor' })).toHaveCount(0);
});
