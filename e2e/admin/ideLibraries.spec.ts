import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/test';

/** Ctrl+click opens the libraries a site uses, to read: declarations first, then the code behind them. */

const SITE = '66666666-6666-6666-6666-666666666666';
const FILES = {
  'package.json': JSON.stringify({ name: 'site', private: true, dependencies: { react: '^19.2.7', '@acme/charm': '2.1.0', plain: '1.0.0' } }),
  'src/main.tsx': `import { charm } from '@acme/charm';
import plain from 'plain';
import { useState } from 'react';
import { near } from './[id]';
export const App = () => <b onClick={() => plain(near)}>{charm(useState(1)[0])}</b>;
`,
  'src/[id].tsx': 'export const near = 1;\n',
};
const TYPES = {
  'node_modules/@acme/charm/package.json': JSON.stringify({ name: '@acme/charm', version: '2.1.0', types: './dist/index.d.ts' }),
  'node_modules/@acme/charm/dist/index.d.ts': "export { charm } from './charm';\n",
  'node_modules/@acme/charm/dist/charm.d.ts': "import type { Amount } from './amount';\n\nexport declare function charm(amount: Amount): string;\n",
  'node_modules/@acme/charm/dist/amount.d.ts': 'export type Amount = number;\n',
  'node_modules/plain/package.json': JSON.stringify({ name: 'plain', version: '1.0.0', main: 'plain.js' }),
};
const SOURCES: Record<string, { entry: string; files: Record<string, string> }> = {
  '@acme/charm@2.1.0': {
    entry: 'dist/index.js',
    files: { 'README.md': '# Charm', 'dist/index.js': "export { charm } from './charm.js';", 'dist/charm.js': "const unit = 'x';\nexport function charm(amount) {\n  return unit + amount;\n}\n" },
  },
  'plain@1.0.0': { entry: 'plain.js', files: { 'plain.js': 'module.exports = function plain() {};\n' } },
  'react@19.2.7': { entry: 'index.js', files: { 'index.js': "module.exports = require('./cjs/react.development.js');\n", 'cjs/react.development.js': 'exports.useState = function () {};\n' } },
};

const shown = (page: Page) =>
  page.evaluate(async () => {
    const { monaco } = await import('/src/features/site-source/monaco-setup.ts' as string);
    const { pathOfUri } = await import('/src/features/site-source/paths.ts' as string);
    const editor = monaco.editor.getEditors()[0];
    const model = editor?.getModel();
    return model && { path: pathOfUri(model.uri.toString()), line: editor.getPosition().lineNumber, readOnly: editor.getRawOptions().readOnly, text: model.getValue() };
  });

/** The `nth` place `name` is written in the open file, clicked with Ctrl held. */
async function ctrlClick(page: Page, name: string, nth = 0) {
  const at = await page.evaluate(
    async ([word, index]) => {
      const { monaco } = await import('/src/features/site-source/monaco-setup.ts' as string);
      const editor = monaco.editor.getEditors()[0];
      const { startLineNumber, startColumn } = editor.getModel().findMatches(word, false, false, true, '`~!@#$%^&*()-=+[{]}\\|;:\'",.<>/?', false)[index as number].range;
      editor.revealLine(startLineNumber);
      const seen = editor.getScrolledVisiblePosition({ lineNumber: startLineNumber, column: startColumn + 1 });
      const box = editor.getDomNode().getBoundingClientRect();
      return { x: box.x + seen.left + 2, y: box.y + seen.top + seen.height / 2 };
    },
    [name, nth] as const,
  );
  await page.keyboard.down('Control');
  await page.mouse.move(at.x - 1, at.y);
  await page.mouse.move(at.x, at.y);
  await page.mouse.click(at.x, at.y);
  await page.keyboard.up('Control');
}

test('ctrl+click reads a library: its types, its code, and back', async ({ page, api }) => {
  test.setTimeout(120_000);
  const saved: string[] = [];
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  api
    .on('GET', '/api/admin/sites/:id', { id: SITE, name: 'Shop', renderMode: 'ReactApp', activeBuildId: null, builds: [], environmentKey: SITE })
    .on('GET', '/api/admin/sites/:id/ide', { branch: 'main', baseSha: 'abc1234', version: 1, files: FILES, hashes: Object.fromEntries(Object.keys(FILES).map((p) => [p, `h-${p}`])) })
    .on('PATCH', '/api/admin/sites/:id/ide/files', ({ body }: { body: unknown }) => {
      saved.push(JSON.stringify(body));
      return { version: 2, hashes: {} };
    })
    .on('GET', '/api/admin/sites/:id/git/changes', [])
    .on('GET', '/api/admin/sites/:id/git/branches', [{ name: 'main', isDefault: true }])
    .on('GET', '/api/admin/sites/:id/git/history', [])
    .on('GET', '/api/admin/ai/conversations', [])
    .on('POST', '/api/admin/sites/:id/packages/types', { files: TYPES, missing: [] })
    .on('GET', '/api/admin/sites/:id/packages/source', ({ query }: { query: URLSearchParams }) => {
      const { entry, files } = SOURCES[`${query.get('name')}@${query.get('version')}`];
      const file = query.get('file');
      return { name: query.get('name'), version: query.get('version'), entry, files: Object.keys(files), text: file ? files[file] : null };
    });

  await page.setViewportSize({ width: 1600, height: 950 });
  await page.goto(`/sites/${SITE}`);
  await page.getByText('main.tsx').first().click({ timeout: 60_000 });
  const bar = page.getByTestId('library-bar');
  await expect.poll(async () => (await shown(page))?.path, { timeout: 60_000 }).toBe('src/main.tsx');

  // Declarations, at the definition, however many files re-export it. Retried: the types arrive after the editor.
  await expect(async () => {
    if ((await shown(page))?.path === 'src/main.tsx') await ctrlClick(page, 'charm', 2);
    await expect(bar).toContainText('@acme/charm 2.1.0 (read-only)', { timeout: 2000 });
  }).toPass({ timeout: 60_000 });
  expect(await shown(page)).toMatchObject({ path: 'node_modules/@acme/charm/dist/charm.d.ts', line: 3, readOnly: true });
  await expect(page.locator('button[title="node_modules/@acme/charm/dist/charm.d.ts"]')).toBeVisible();

  // And on from there, inside the library.
  await ctrlClick(page, 'Amount', 1);
  await expect.poll(async () => (await shown(page))?.path).toBe('node_modules/@acme/charm/dist/amount.d.ts');
  await bar.getByRole('button', { name: 'Back' }).click();
  await expect.poll(async () => (await shown(page))?.path).toBe('node_modules/@acme/charm/dist/charm.d.ts');

  // The code behind the name under the cursor.
  await ctrlClick(page, 'charm');
  await bar.getByRole('button', { name: 'Show code' }).click();
  await expect.poll(() => shown(page)).toMatchObject({ path: 'node_modules/@acme/charm/dist/charm.js', line: 2, readOnly: true });
  await page.keyboard.type('zzz');
  expect((await shown(page))?.text).toBe(SOURCES['@acme/charm@2.1.0'].files['dist/charm.js']);

  await bar.getByRole('button', { name: 'Browse files' }).click();
  await page.getByRole('option', { name: 'README.md' }).click();
  await expect.poll(async () => (await shown(page))?.text).toBe('# Charm');
  for (let i = 0; i < 3; i++) await bar.getByRole('button', { name: 'Back' }).click();
  await expect.poll(() => shown(page)).toMatchObject({ path: 'src/main.tsx', line: 5, readOnly: false });
  await expect(bar).toBeHidden();

  // The package's name leads to its first file, and the code of that is one file, not a search for `export`.
  await ctrlClick(page, '@acme');
  await expect.poll(async () => (await shown(page))?.path).toBe('node_modules/@acme/charm/dist/index.d.ts');
  const asked = () => api.requests.filter((r) => r.path.endsWith('/packages/source') && r.query.get('file')).length;
  const before = asked();
  await bar.getByRole('button', { name: 'Show code' }).click();
  await expect.poll(async () => (await shown(page))?.path).toBe('node_modules/@acme/charm/dist/index.js');
  expect(asked() - before).toBe(1);
  await page.locator('button[title="src/main.tsx"]').click();

  // @types/react describes react, whose code is asked for by the version the site has.
  await ctrlClick(page, 'useState', 1);
  await expect.poll(async () => (await shown(page))?.path).toBe('node_modules/@types/react/index.d.ts');
  await bar.getByRole('button', { name: 'Show code' }).click();
  await expect(bar).toContainText('react 19.2.7 (read-only)');
  expect((await shown(page))?.path).toBe('node_modules/react/cjs/react.development.js');
  await page.locator('button[title="src/main.tsx"]').click();

  // One that publishes no types opens at its code.
  await ctrlClick(page, 'plain', 2);
  await expect.poll(async () => (await shown(page))?.path).toBe('node_modules/plain/plain.js');
  await page.locator('button[title="src/main.tsx"]').click();

  // The project's own files still open, to edit, whatever their name.
  await ctrlClick(page, 'near', 1);
  await expect.poll(() => shown(page)).toMatchObject({ path: 'src/[id].tsx', readOnly: false });
  await expect(bar).toBeHidden();
  await page.keyboard.press('Control+End');
  await page.keyboard.type('// mine');
  await expect.poll(() => saved.join(), { timeout: 15_000 }).toContain('src/[id].tsx');
  expect(saved.join()).not.toMatch(/node_modules|%5B/);
  expect(errors.filter((e) => e.includes('Debug Failure'))).toEqual([]);
});
