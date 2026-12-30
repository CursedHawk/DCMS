import { serveNpm } from '../fixtures/npm';
import { test, expect } from '../fixtures/test';

/** A React site's npm packages (ADR 0051): searched, added into the draft with their lock, and what npm warns about. */

const SITE = '66666666-6666-6666-6666-666666666666';
const manifest = (deps: Record<string, string>) => JSON.stringify({ name: 'site', private: true, dependencies: deps }, null, 2);
const lock = (packages: Record<string, unknown>) => JSON.stringify({ lockfileVersion: 3, packages: { '': {}, ...packages } });
const FILES = {
  'src/main.tsx': "import { charm } from 'typed-charm';\nexport const wrong: number = charm;\n",
  'package.json': manifest({ react: '19.2.7' }),
};

test('packages are added to a site, typed, and their advisories shown', async ({ page, api }) => {
  test.setTimeout(120_000);
  const next = { 'package.json': manifest({ react: '19.2.7', 'typed-charm': '2.1.0' }), 'package-lock.json': lock({ 'node_modules/typed-charm': { version: '2.1.0' } }) };
  const packages = await serveNpm(page, [
    {
      name: 'typed-charm',
      version: '2.1.0',
      files: {
        'package.json': JSON.stringify({ name: 'typed-charm', version: '2.1.0', exports: { '.': { types: './dist/charm.d.mts' } } }),
        'dist/charm.d.mts': 'export declare const charm: string;',
      },
    },
  ]);
  api
    .on('GET', '/api/admin/sites/:id', { id: SITE, name: 'Shop', renderMode: 'ReactApp', activeBuildId: null, builds: [], environmentKey: SITE })
    .on('GET', '/api/admin/sites/:id/ide', { branch: 'main', baseSha: 'abc1234', version: 1, files: FILES, hashes: Object.fromEntries(Object.keys(FILES).map((p) => [p, `h-${p}`])) })
    .on('PATCH', '/api/admin/sites/:id/ide/files', { version: 2, hashes: {} })
    .on('GET', '/api/admin/sites/:id/git/changes', [])
    .on('GET', '/api/admin/sites/:id/git/branches', [{ name: 'main', isDefault: true }])
    .on('GET', '/api/admin/sites/:id/git/history', [])
    .on('GET', '/api/admin/ai/conversations', [])
    .on('GET', '/api/admin/sites/:id/packages/search', [
      { name: 'typed-charm', version: '2.1.0', description: 'Charms', weekly: 1234567, published: '2026-11-01T00:00:00Z', license: 'MIT' },
    ])
    .on('POST', '/api/admin/sites/:id/packages', { files: next, advisories: [] })
    .on('POST', '/api/admin/sites/:id/packages/installed', { packages })
    .on('POST', '/api/admin/sites/:id/packages/advisories', {
      advisories: [
        { name: 'typed-charm', version: '2.1.0', severity: 'high', title: 'Charms can break', url: 'https://github.com/advisories/x', malware: false, dev: false },
        { name: 'vite', version: '6.0.0', severity: 'high', title: 'Dev server only', url: 'https://github.com/advisories/y', malware: false, dev: true },
      ],
    });

  await page.setViewportSize({ width: 1600, height: 950 });
  await page.goto(`/sites/${SITE}`);
  await page.getByRole('button', { name: 'Packages' }).click({ timeout: 60_000 });
  const view = page.getByTestId('site-packages');
  await expect(view.getByTestId('package-react')).toBeVisible();

  await view.getByLabel('Search packages…').fill('charm');
  await expect(view.getByText('1.2M weekly downloads')).toBeVisible();
  await view.getByRole('button', { name: 'Add', exact: true }).click();
  await expect(view.getByTestId('package-typed-charm')).toBeVisible();
  const sent = api.requests.find((r) => r.method === 'POST' && r.path.endsWith('/packages'));
  expect(sent?.body).toMatchObject({ changes: [{ name: 'typed-charm', remove: false }], files: { 'package.json': FILES['package.json'] } });

  // What reaches visitors is listed; a build tool's dev server is not.
  await expect(view.getByTestId('package-advisories')).toContainText('Charms can break');
  await expect(view.getByTestId('package-advisories')).not.toContainText('Dev server only');

  // Its own declarations, found through `exports`: a string is not a number.
  await page.getByText('main.tsx').first().click();
  await expect(page.locator('.monaco-editor .squiggly-error').first()).toBeVisible({ timeout: 30_000 });
  await page.locator('.monaco-editor').getByText('wrong').first().hover();
  await expect(page.getByText("Type 'string' is not assignable to type 'number'").first()).toBeVisible({ timeout: 15_000 });
});
