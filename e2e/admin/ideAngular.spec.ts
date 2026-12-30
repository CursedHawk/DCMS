import type { Page } from '@playwright/test';
import { serveAngular as serve, SITE, starter } from '../fixtures/angularSite';
import { test, expect } from '../fixtures/test';

/** An Angular site in the code editor: its preview is compiled in the browser, like a React site's. */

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
