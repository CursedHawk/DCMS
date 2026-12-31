import type { Page } from '@playwright/test';
import { serveAngular, SITE, starter } from '../fixtures/angularSite';
import { serveRunner } from '../fixtures/runner';
import { test, expect } from '../fixtures/test';

/**
 * A NodeApp site (ADR 0052): the editor opens in an isolated page, and the preview is the site's own
 * `ng serve`, run by Node in the browser at another origin.
 */

const preview = (page: Page) => page.frameLocator('iframe[title="Preview"]').frameLocator('#site');

test('the preview is the site’s own dev server, in the browser', async ({ page, api }) => {
  test.setTimeout(300_000); // Installs Angular's packages from npm, and builds with them.
  const runner = await serveRunner();
  try {
    serveAngular(api, starter(), { renderMode: 'NodeApp', runnerUrl: runner.url });
    await page.setViewportSize({ width: 1600, height: 950 });
    await page.goto(`/sites/${SITE}`);
    // Isolation belongs to the document, so the editor moved to its own address with a page load.
    await expect(page).toHaveURL(`/sites/${SITE}/node`);
    expect(await page.evaluate(() => window.crossOriginIsolated)).toBe(true);
    const failure = page.getByText('Build error');
    await expect(async () => {
      await expect(failure).toBeHidden({ timeout: 100 });
      await expect(preview(page).getByRole('heading', { level: 1, name: 'Your site' })).toBeVisible({ timeout: 1000 });
    }).toPass({ timeout: 240_000 });

    // Its API calls reach the console's preview proxy, two frames up.
    await preview(page).getByRole('link', { name: 'First post' }).first().click();
    await expect(preview(page).getByText('Body text')).toBeVisible();
    await expect(page.getByRole('textbox', { name: /address|path/i })).toHaveValue('/news/post/first-post');

    // The site's code reaches nothing of the console's: not its page, its storage or its window. (Its API
    // is the edge's to refuse, BffGuardTests; here Playwright would let any origin read a mocked answer.)
    const reach = await preview(page).locator('body').evaluate(async () => {
      const tried = async (attempt: () => unknown) => {
        try {
          return `reached: ${String(await attempt())}`;
        } catch (e) {
          return (e as Error).name;
        }
      };
      return {
        page: await tried(() => window.top!.document.title),
        storage: await tried(() => window.top!.localStorage.length),
        window: await tried(() => (window.top!.location.href = 'about:blank')),
        // Through the bridge that carries the site's own calls, asking for more than those.
        bridge: await tried(() => fetch('/api/admin/tenants').then((r) => (r.ok ? 'answered' : Promise.reject(new Error(String(r.status)))))),
      };
    });
    expect(reach).toEqual({ page: 'SecurityError', storage: 'SecurityError', window: 'SecurityError', bridge: 'Error' });
    await expect(page).toHaveURL(`/sites/${SITE}/node`);

    // Opened again with the same files it shows what was built last, before anything has started.
    const kept = () => page.frames().find((frame) => frame.url().startsWith(runner.url) && frame.parentFrame() === page.mainFrame())!.evaluate(async () => !!(await caches.match('/page/key')));
    await expect.poll(kept, { timeout: 60_000 }).toBe(true);
    await page.reload();
    await expect(preview(page).getByRole('heading', { level: 1, name: 'Your site' })).toBeVisible({ timeout: 10_000 });
    await expect(preview(page).getByRole('link', { name: 'First post' }).first()).toBeVisible();

    // A mistake is the compiler's own, placed in the file. It is also the change that brings in the server's page.
    await page.getByRole('button', { name: 'site.ts', exact: true }).click();
    await page.locator('.monaco-editor .view-lines').first().click();
    await page.keyboard.press('Control+Home');
    await page.keyboard.type('export const broken: number = "text";\n');
    await expect(page.getByText(/not assignable to type 'number'/).first()).toBeVisible({ timeout: 60_000 });
  } finally {
    runner.close();
  }
});
