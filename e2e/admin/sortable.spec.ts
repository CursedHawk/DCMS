import type { Page } from '@playwright/test';
import { keyboardDrag, pointerDrag, touchDrag } from '../fixtures/dnd';
import { data, expect, test } from '../fixtures/test';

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

/** The console with a line-up field on the post type and a list in the Blog's settings. */
function withLists(api: { on: (method: string, path: string, reply: unknown) => unknown }) {
  const blog = data.PLUGIN_CATALOG[0]!;
  const post = blog.contentTypes[0]!;
  api.on('GET', '/api/admin/plugins/catalog', [
    {
      ...blog,
      configJsonSchema: JSON.stringify({
        type: 'object',
        properties: { menu: { type: 'array', title: 'Menu', items: { type: 'string' }, default: ['one', 'two', 'three'] } },
      }),
      contentTypes: [
        {
          ...post,
          fields: [...post.fields, { name: 'lineup', type: 'Json', required: false, reference: { targetPluginId: 'roster', contentType: 'member' } }],
        },
      ],
    },
  ]);
}

test('a gallery is put in order by dragging its pictures', async ({ page, api }) => {
  withLists(api);
  await page.goto('/apps/press-room/content/post');
  await page.getByRole('button', { name: 'New item' }).first().click();
  const editor = page.getByRole('dialog');
  await editor.getByRole('button', { name: 'Add images' }).click();
  await page.getByRole('button', { name: 'Add all' }).click();
  await page.keyboard.press('Escape');

  const handles = editor.getByRole('button', { name: /^Reorder .*png$/ });
  const pictures = () => handles.evaluateAll((all) => all.map((b) => b.getAttribute('aria-label')));
  await expect(handles).toHaveCount(2);
  const before = await pictures();
  await pointerDrag(editor.getByRole('button', { name: before[0]! }), editor.getByRole('button', { name: before[1]! }));
  await expect.poll(pictures).toEqual([...before].reverse());
});

test('a guest typed into a line-up takes the name along when dragged', async ({ page, api }) => {
  withLists(api);
  await page.goto('/apps/press-room/content/post');
  await page.getByRole('button', { name: 'New item' }).first().click();
  const editor = page.getByRole('dialog');
  const guests = editor.getByPlaceholder('Performer name');
  for (const [i, name] of ['Ada', 'Bob', 'Cyd'].entries()) {
    await editor.getByRole('button', { name: 'Add guest' }).click();
    await guests.nth(i).fill(name);
  }
  const names = () => guests.evaluateAll((all) => all.map((e) => (e as HTMLInputElement).value));
  await pointerDrag(handle(page, 'Ada'), handle(page, 'Cyd'));
  await expect.poll(names).toEqual(['Bob', 'Cyd', 'Ada']);
  // Removing one keeps the others' rows.
  await editor.getByRole('button', { name: 'remove' }).first().click();
  await expect(guests).toHaveCount(2);
  await expect.poll(names).toEqual(['Cyd', 'Ada']);
});

test('a list in an app\u2019s settings is reordered by dragging', async ({ page, api }) => {
  withLists(api);
  await page.goto('/apps/press-room/settings');
  const inputs = page.locator('.array-item input');
  await expect(inputs).toHaveCount(3);
  const values = () => inputs.evaluateAll((all) => all.map((e) => (e as HTMLInputElement).value));
  await expect.poll(values).toEqual(['one', 'two', 'three']);
  await pointerDrag(handle(page, 'item 1'), handle(page, 'item 3'));
  await expect.poll(values).toEqual(['two', 'three', 'one']);
  await page.getByRole('button', { name: 'Move item up' }).nth(2).click();
  await expect.poll(values).toEqual(['two', 'one', 'three']);
});
