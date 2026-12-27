import type { Page } from '@playwright/test';
import { keyboardDrag, pointerDrag, touchDrag } from '../fixtures/dnd';
import { expect, test } from '../fixtures/test';

/*
 * The shared ordered list (`SortableList`, ADR 0049), driven through a table's column chooser:
 * mouse, finger and keyboard each move an item, and a screen reader is told in words.
 */

const names = (page: Page) => page.getByRole('list', { name: 'Columns' }).getByRole('listitem').locator('label').allTextContents();
const handle = (page: Page, name: string) => page.getByRole('button', { name: `Reorder ${name}`, exact: true });

/** The chooser, open; `problems` collects what React or the library complains about (StrictMode is on). */
async function openChooser(page: Page) {
  const problems: string[] = [];
  // Sockets are left out: whether the dev server's own can connect depends on the machine.
  page.on('console', (m) => m.type() === 'error' && !/websocket/i.test(m.text()) && problems.push(m.text()));
  page.on('pageerror', (e) => problems.push(e.message));
  await page.goto('/content');
  await page.getByRole('button', { name: 'Columns' }).click();
  await expect(handle(page, 'Title')).toBeVisible();
  const before = await names(page);
  expect(before.slice(0, 3)).toEqual(['Title', 'Slug', 'Status']);
  return { problems, rest: before.slice(3) };
}

test('the mouse moves an item by its handle', async ({ page }) => {
  const { problems, rest } = await openChooser(page);
  await pointerDrag(handle(page, 'Title'), handle(page, 'Status'));
  await expect.poll(() => names(page)).toEqual(['Slug', 'Status', 'Title', ...rest]);
  // And again, from where it is now: the library and React agree on the order.
  await pointerDrag(handle(page, 'Title'), handle(page, 'Slug'));
  await expect.poll(() => names(page)).toEqual(['Title', 'Slug', 'Status', ...rest]);
  expect(problems).toEqual([]);
});

test('the keyboard moves an item, says so, and Escape puts it back', async ({ page }) => {
  const { problems, rest } = await openChooser(page);
  await keyboardDrag(handle(page, 'Title'), 'ArrowDown');
  await expect.poll(() => names(page)).toEqual(['Slug', 'Title', 'Status', ...rest]);
  await expect(page.getByText('Dropped Title at position 2.')).toBeAttached();

  // The handle keeps the focus, so the next move needs no hunting for it.
  await expect(handle(page, 'Title')).toBeFocused();

  await handle(page, 'Title').hover();
  await page.keyboard.press('Space');
  await expect(page.getByText('Picked up Title.')).toBeAttached();
  await page.keyboard.press('ArrowDown');
  await expect(page.getByText('Title is now at position 3.')).toBeAttached();
  await page.keyboard.press('Escape');
  await expect(page.getByText('Title is back where it was.')).toBeAttached();
  await expect.poll(() => names(page)).toEqual(['Slug', 'Title', 'Status', ...rest]);
  expect(problems).toEqual([]);
});

test.describe('on a touch screen', () => {
  test.use({ hasTouch: true });
  test('a finger moves an item by its handle', async ({ page }) => {
    const { problems, rest } = await openChooser(page);
    await touchDrag(handle(page, 'Title'), handle(page, 'Status'));
    await expect.poll(() => names(page)).toEqual(['Slug', 'Status', 'Title', ...rest]);
    expect(problems).toEqual([]);
  });
});
