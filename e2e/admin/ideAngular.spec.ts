import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';
import type { Page } from '@playwright/test';
import type { MockApi } from '../fixtures/api';
import { test, expect } from '../fixtures/test';

/** An Angular site in the code editor: its preview is compiled in the browser, like a React site's. */

const SITE = '77777777-7777-7777-7777-777777777777';
const PACKAGES = join(import.meta.dirname, '../../packages');

/** The starter as a new site holds it (SiteTemplates.cs), with the sample tenant's API client. */
function starter(): Record<string, string> {
  const files: Record<string, string> = {};
  const add = (from: string, to = '') => {
    const root = join(PACKAGES, from);
    const walk = (path: string) => {
      if (statSync(path).isDirectory()) readdirSync(path).forEach((name) => walk(join(path, name)));
      else files[join(to, relative(root, path))] = readFileSync(path, 'utf8');
    };
    walk(root);
  };
  const react = 'site-template-react';
  add('site-template-angular/template');
  add(`${react}/shared/src/api`, 'src/api');
  add(`${react}/shared/src/styles`, 'src/styles');
  for (const file of ['src/dcms/analytics.ts', 'src/dcms/access-core.ts', 'src/lib/api.ts']) files[file] = readFileSync(join(PACKAGES, react, 'shared', file), 'utf8');
  for (const file of ['src/lib/content.ts', 'src/site.ts', 'src/styles.css']) files[file] = readFileSync(join(PACKAGES, react, 'templates/content', file), 'utf8');
  files['src/api/manifest.json'] = JSON.stringify({ fingerprint: 'fp', files: [] });
  return files;
}

function serve(api: MockApi, files: Record<string, string>) {
  const item = { id: 'a1', slug: 'first-post', data: { title: 'First post', summary: 'Hello', body: '<p>Body text</p>' }, publishedAt: '2026-12-01T10:00:00Z' };
  api
    .on('GET', '/api/admin/sites/:id', { id: SITE, name: 'Shop', renderMode: 'ReactApp', activeBuildId: null, builds: [], environmentKey: SITE })
    .on('GET', '/api/admin/sites/:id/ide', { branch: 'main', baseSha: 'abc1234', version: 1, files, hashes: Object.fromEntries(Object.keys(files).map((p) => [p, `h-${p}`])) })
    .on('PATCH', '/api/admin/sites/:id/ide/files', { version: 2, hashes: {} })
    .on('POST', '/api/admin/sites/:id/packages/installed', { packages: installed(files) })
    .on('GET', '/api/admin/sites/:id/git/changes', [])
    .on('GET', '/api/admin/sites/:id/git/branches', [{ name: 'main', isDefault: true }])
    .on('GET', '/api/admin/sites/:id/git/history', [])
    .on('GET', '/api/admin/sites/:id/builds', [])
    .on('GET', '/api/admin/ai/conversations', [])
    .on('GET', '/api/admin/sites/:id/preview/api/:instance/:type', { items: [item], page: 1, pageSize: 3, totalCount: 1 })
    .on('GET', '/api/admin/sites/:id/preview/api/:instance/:type/:slug', item)
    .on('GET', '/api/admin/sites/:id/preview/api/analytics/status', { enabled: false })
    .on('GET', '/api/admin/sites/:id/preview/api/ga/config', {})
    .on('GET', '/api/admin/api-fingerprint', { fingerprint: 'fp' });
}

/** What the server answers: the locked packages a browser can use, the site's own first. */
function installed(files: Record<string, string>) {
  const { packages } = JSON.parse(files['package-lock.json']) as { packages: Record<string, { version: string; resolved: string; integrity: string; dev?: boolean }> };
  const own = Object.keys((JSON.parse(files['package.json']) as { dependencies: object }).dependencies);
  return Object.entries(packages)
    .filter(([path, p]) => path && !p.dev)
    .map(([path, p]) => ({ path, name: path.replace(/^.*node_modules\//, ''), version: p.version, resolved: p.resolved, integrity: p.integrity }))
    .sort((a, b) => Number(own.includes(b.name)) - Number(own.includes(a.name)));
}

const preview = (page: Page) => page.frameLocator('iframe[title*="review"]');

test('an Angular site previews in the browser and moves between its pages', async ({ page, api }) => {
  test.setTimeout(180_000); // Angular comes from esm.sh, a file at a time.
  serve(api, starter());
  await page.setViewportSize({ width: 1600, height: 950 });
  await page.goto(`/sites/${SITE}`);
  await expect(preview(page).getByRole('heading', { level: 1, name: 'Your site' })).toBeVisible({ timeout: 120_000 });
  // A component with signal inputs, a template file, and data through the preview's API proxy.
  await preview(page).getByRole('link', { name: 'First post' }).first().click();
  await expect(preview(page).getByRole('heading', { level: 1, name: 'First post' })).toBeVisible();
  await expect(preview(page).getByText('Body text')).toBeVisible();
  // The address bar follows the router, and drives it.
  const bar = page.getByRole('textbox', { name: /address|path/i });
  await expect(bar).toHaveValue('/news/post/first-post');
  await page.getByRole('button', { name: 'Back', exact: true }).click();
  await expect(preview(page).getByRole('heading', { level: 1, name: 'Your site' })).toBeVisible();
  await bar.fill('/news/post');
  await bar.press('Enter');
  await expect(preview(page).getByRole('heading', { level: 1, name: 'News' })).toBeVisible();
});

/** In the page: the open file's markers, and what the editor's own providers answer in a file. */
const markers = (page: Page, path: string) =>
  page.evaluate(async (file) => {
    const { monaco } = await import('/src/features/site-source/monaco-setup.ts' as string);
    return monaco.editor.getModelMarkers({ resource: monaco.Uri.parse(`file:///${file}`) }).map((m: { code: string; message: string }) => `${m.code} ${m.message}`) as string[];
  }, path);

const replace = (page: Page, path: string, from: string, to: string) =>
  page.evaluate(
    async ([file, a, b]) => {
      const { monaco } = await import('/src/features/site-source/monaco-setup.ts' as string);
      const model = monaco.editor.getModel(monaco.Uri.parse(`file:///${file}`));
      model.pushEditOperations([], [{ range: model.findMatches(a, false, false, true, null, false)[0].range, text: b }], () => null);
    },
    [path, from, to],
  );

test("a template file is checked and completed against its component's class", async ({ page, api }) => {
  test.setTimeout(180_000); // The declarations come from npm.
  const files = starter();
  serve(api, files);
  await page.setViewportSize({ width: 1600, height: 950 });
  await page.goto(`/sites/${SITE}`);
  await page.getByRole('button', { name: 'app.html', exact: true }).click({ timeout: 60_000 });
  const template = 'src/app/app.html';

  await replace(page, template, '{{ site.name }}', '{{ site.nam }}');
  await expect.poll(() => markers(page, template), { timeout: 90_000 }).toEqual([expect.stringContaining("Property 'nam' does not exist")]);
  await replace(page, template, '{{ site.nam }}', '{{ site.name }}');
  await expect.poll(() => markers(page, template)).toEqual([]);

  // The class changed instead: the template it no longer fits says so.
  await replace(page, 'src/app/app.ts', 'protected readonly year', 'protected readonly years');
  await expect.poll(() => markers(page, template)).toEqual([expect.stringContaining("Property 'year' does not exist")]);
  await replace(page, 'src/app/app.ts', 'protected readonly years', 'protected readonly year');
  await expect.poll(() => markers(page, template)).toEqual([]);

  // Completion, as somebody typing in the template sees it.
  await page.evaluate(async () => {
    const { monaco } = await import('/src/features/site-source/monaco-setup.ts' as string);
    const editor = monaco.editor.getEditors()[0];
    const { endLineNumber, endColumn } = editor.getModel().findMatches('{{ site.', false, false, true, null, false)[0].range;
    editor.setPosition({ lineNumber: endLineNumber, column: endColumn });
    editor.focus();
    editor.trigger('test', 'editor.action.triggerSuggest', {});
  });
  await expect(page.locator('.suggest-widget').getByText('tagline')).toBeVisible();
});
