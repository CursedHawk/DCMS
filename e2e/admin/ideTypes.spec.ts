import { test, expect } from '../fixtures/test';

/** The code editor underlines what the site's own compiler would, and nothing else. */

const SITE = '66666666-6666-6666-6666-666666666666';
const FILES = {
  'package.json': JSON.stringify({ name: 'site', private: true, dependencies: { react: '19.2.7', zod: '4.6.7' } }),
  // Comments and a trailing comma: fine in a tsconfig.
  'tsconfig.json': '{\n  // aliases\n  "compilerOptions": { "strict": true, "jsx": "react-jsx", "paths": { "@/*": ["./src/*"] }, },\n  "include": ["src"],\n}\n',
  'src/data.json': '{ "items": [{ "name": "a" }] }',
  'src/Badge.jsx': 'export default function Badge({ label }) { return <b>{label}</b>; }\n',
  'src/site.ts': "export const site = { name: 'Shop' };\n",
  'src/styles.css': '@theme { --color-a: red; }\n.a { @apply flex; }\n',
  'src/main.tsx': `import { z } from 'zod';
import Badge from './Badge';
import data from './data.json';
import photo from './photo.jpeg';
import { site } from '@/site';
import { later } from './later';
const shape = z.object({ name: z.string().refine((v) => v.length > 0) });
export type Shape = z.infer<typeof shape>;
const maybe: (string | null)[] = [];
export const upper = maybe.filter((x) => x !== null).map((x) => x.toUpperCase());
export const dev: boolean = import.meta.env.DEV;
export const App = () => <Badge label={site.name + data.items.map((i) => i.name).join(photo) + later} />;
`,
};

test('valid code is not underlined; a missing file is, until it is there', async ({ page, api }) => {
  test.setTimeout(120_000);
  api
    .on('GET', '/api/admin/sites/:id', { id: SITE, name: 'Shop', renderMode: 'ReactApp', activeBuildId: null, builds: [], environmentKey: SITE })
    .on('GET', '/api/admin/sites/:id/ide', { branch: 'main', baseSha: 'abc1234', version: 1, files: FILES, hashes: Object.fromEntries(Object.keys(FILES).map((p) => [p, `h-${p}`])) })
    .on('PATCH', '/api/admin/sites/:id/ide/files', { version: 2, hashes: {} })
    .on('GET', '/api/admin/sites/:id/git/changes', [])
    .on('GET', '/api/admin/sites/:id/git/branches', [{ name: 'main', isDefault: true }])
    .on('GET', '/api/admin/sites/:id/git/history', [])
    .on('GET', '/api/admin/ai/conversations', [])
    .on('POST', '/api/admin/sites/:id/packages/types', { files: {}, missing: [] });

  await page.setViewportSize({ width: 1600, height: 950 });
  await page.goto(`/sites/${SITE}`);
  await page.getByText('main.tsx').first().click({ timeout: 60_000 });

  /** Every marker on the page, as the editor holds them: an underline out of view counts too. */
  const problems = () =>
    page.evaluate(async () => {
      const { monaco } = await import('/src/features/site-source/monaco-setup.ts' as string);
      return (monaco.editor.getModelMarkers({}) as { severity: number; message: string }[]).filter((m) => m.severity >= 4).map((m) => m.message);
    });
  const missing = "Cannot find module './later' or its corresponding type declarations.";
  await expect.poll(problems, { timeout: 60_000 }).toEqual([missing]);
  await expect(page.locator('.monaco-editor .squiggly-error')).toHaveCount(1);

  // The file arrives from elsewhere (an agent, the file tree) while main.tsx stays open, untouched.
  const vfs = (run: string) =>
    page.evaluate(async (body) => {
      const { useVfs } = await import('/src/features/site-source/vfs.ts' as string);
      new Function('vfs', body)(useVfs.getState());
    }, run);
  await vfs("vfs.writeFile('src/later.ts', 'export const later: string = \"\";')");
  await expect.poll(problems, { timeout: 30_000 }).toEqual([]);
  // And a mistake made in it shows where it is used.
  await vfs("vfs.writeFile('src/later.ts', 'export const other = 1;')");
  await expect.poll(async () => (await problems()).join(), { timeout: 30_000 }).toContain("no exported member 'later'");
  await vfs("vfs.writeFile('src/later.ts', 'export const later: string = \"\";')");
  await expect.poll(problems, { timeout: 30_000 }).toEqual([]);

  for (const path of ['tsconfig.json', 'src/styles.css', 'src/Badge.jsx']) {
    await vfs(`vfs.open('${path}')`);
    await expect(page.locator(`button[title="${path}"]`)).toBeVisible();
    await page.waitForTimeout(1500); // Nothing to wait for: the point is that nothing comes.
    expect(await problems(), path).toEqual([]);
  }

  // A diff holds text, not files of the project.
  await vfs("vfs.openDiff({ path: 'src/main.tsx', original: vfs.files['src/main.tsx'], modified: vfs.files['src/main.tsx'] + 'export const n: number = 1;' })");
  await expect(page.locator('.monaco-diff-editor')).toBeVisible();
  await page.waitForTimeout(2000);
  expect(await problems(), 'diff').toEqual([]);
});
