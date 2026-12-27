import { test, expect, data } from '../fixtures/test';
import { pointerDrag, touchDrag } from '../fixtures/dnd';

/**
 * The media library: the drag-and-drop the brief asked for, and the page tour.
 *
 * <p>Dragging is the one interaction in this product that a jsdom test genuinely cannot make a
 * claim about. `dnd.test.ts` covers what the payload should be; only a browser can say whether
 * dropping an asset on a folder tile actually moves it.</p>
 */

/*
 * A folder appears twice on this page by design — once in the rail and once as a tile in the
 * grid — so every folder locator here says which. The tile is the drop target.
 */
const tile = (page: import('@playwright/test').Page, name: string) =>
  page.getByRole('button', { name: new RegExp(`^${name} \\d+ file`) });

test('the library lists folders and assets together', async ({ page }) => {
  await page.goto('/media');

  await expect(tile(page, 'Brand')).toBeVisible();
  await expect(tile(page, 'Press kit')).toBeVisible();
  await expect(page.getByText('logo.png')).toBeVisible();
});

/** A file's card or row. */
const file = (page: import('@playwright/test').Page, name: string) => page.locator('div.group').filter({ hasText: name }).first();
/** A folder's row in the tree. */
const row = (page: import('@playwright/test').Page, name: string) =>
  page.locator('aside div.group').filter({ hasText: name }).first();

const FOLDER_LOGOS = 'bbbbbbbb-0000-0000-0000-000000000003';
/** Brand holds Logos; Press kit stands beside it. */
const NESTED = [
  ...data.MEDIA_FOLDERS,
  { id: FOLDER_LOGOS, name: 'Logos', parentId: data.FOLDER_BRAND, createdAt: '2026-08-03T09:00:00Z', assetCount: 0 },
];

test('dragging an asset onto a folder moves it, and Undo moves it back', async ({ page, api }) => {
  await page.goto('/media');
  await expect(page.getByText('unfiled-shot.png')).toBeVisible();

  await pointerDrag(file(page, 'unfiled-shot.png'), tile(page, 'Press kit'));

  await expect(page.getByText('Moved 1 file')).toBeVisible();

  const move = api.requestsTo('POST', '/api/admin/media/move').at(-1);
  expect(move?.body).toEqual({ ids: [data.ASSET_LOOSE], folderId: data.FOLDER_PRESS });
  // The drag was not also a click: the file did not open.
  await expect(page.getByRole('dialog')).toHaveCount(0);

  await page.getByRole('button', { name: 'Undo' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/media/move').length).toBe(2);
  expect(api.requestsTo('POST', '/api/admin/media/move').at(-1)?.body).toEqual({ ids: [data.ASSET_LOOSE], folderId: null });
});

test('dragging one of several selected assets moves the whole selection', async ({ page, api }) => {
  await page.goto('/media');
  await expect(page.getByText('logo.png')).toBeVisible();

  // What every file manager does. Getting it backwards — moving only the dragged item while five
  // others sit selected — is the kind of surprise that costs somebody a re-sort of their library.
  const checkboxes = page.getByRole('button', { name: 'Select', exact: true });
  await expect(checkboxes).toHaveCount(data.MEDIA_ASSETS.length);
  for (let i = 0; i < data.MEDIA_ASSETS.length; i++) {
    // `force` because the checkbox is only opaque on hover; it is in the layout either way.
    await checkboxes.nth(i).click({ force: true });
  }

  /*
   * Wait for the selection bar before dragging, not merely for the clicks to return.
   * Selecting swaps the toolbar for the bulk-action bar, which reflows the grid — dragging into
   * that reflow resolved a stale element and the drop landed nowhere, about one run in three.
   */
  await expect(page.getByText(`${data.MEDIA_ASSETS.length} selected`)).toBeVisible();

  await pointerDrag(file(page, 'logo.png'), tile(page, 'Press kit'));

  await expect
    .poll(() => api.requestsTo('POST', '/api/admin/media/move').length)
    .toBeGreaterThan(0);
  const move = api.requestsTo('POST', '/api/admin/media/move').at(-1);
  expect((move?.body as { ids: string[] }).ids).toHaveLength(data.MEDIA_ASSETS.length);
});

test('files from the desktop dropped on a folder are uploaded into it', async ({ page, api }) => {
  api.on('POST', '/api/admin/media', { id: 'new-file' });
  await page.goto('/media');
  await expect(tile(page, 'Press kit')).toBeVisible();

  // Text dragged over a folder is nothing to it.
  await tile(page, 'Press kit').dispatchEvent('drop', {
    dataTransfer: await page.evaluateHandle(() => {
      const transfer = new DataTransfer();
      transfer.setData('text/plain', 'hello');
      return transfer;
    }),
  });
  const upload = page.waitForRequest((r) => r.method() === 'POST' && r.url().endsWith('/api/admin/media'));
  await tile(page, 'Press kit').dispatchEvent('drop', {
    dataTransfer: await page.evaluateHandle(() => {
      const transfer = new DataTransfer();
      transfer.items.add(new File(['x'], 'poster.png', { type: 'image/png' }));
      return transfer;
    }),
  });

  const body = (await upload).postDataBuffer()?.toString() ?? '';
  expect(body).toContain('poster.png');
  expect(body).toContain(data.FOLDER_PRESS);
  await expect.poll(() => api.requestsTo('POST', '/api/admin/media').length).toBe(1);
  expect(api.requestsTo('POST', '/api/admin/media/move')).toEqual([]);
});

test('a folder dragged into another moves there, and never into what it holds', async ({ page, api }) => {
  api.on('GET', '/api/admin/media/folders', NESTED);
  await page.goto('/media');

  await page.getByRole('button', { name: 'Folders in Brand' }).click();
  await pointerDrag(row(page, 'Brand'), row(page, 'Logos'));
  await page.waitForTimeout(300);
  expect(api.requestsTo('POST', `/api/admin/media/folders/${data.FOLDER_BRAND}/move`)).toEqual([]);

  await pointerDrag(tile(page, 'Press kit'), row(page, 'Logos'));
  await expect(page.getByText('Moved “Press kit”')).toBeVisible();
  expect(api.requestsTo('POST', `/api/admin/media/folders/${data.FOLDER_PRESS}/move`).map((r) => r.body))
    .toEqual([{ parentId: FOLDER_LOGOS }]);
});

test('a drag resting on a closed folder opens it', async ({ page, api }) => {
  api.on('GET', '/api/admin/media/folders', NESTED);
  await page.goto('/media');
  await expect(row(page, 'Logos')).toHaveCount(0);

  await pointerDrag(file(page, 'unfiled-shot.png'), row(page, 'Brand'), { drop: false });
  await expect(row(page, 'Logos')).toBeVisible();
  await page.keyboard.press('Escape');
  await page.mouse.up();
  await page.waitForTimeout(200);
  expect(api.requestsTo('POST', '/api/admin/media/move')).toEqual([]);
});

test('the open folder is in the address, and its path leads back up', async ({ page, api }) => {
  api.on('GET', '/api/admin/media/folders', NESTED);
  await page.goto(`/media?folder=${FOLDER_LOGOS}`);
  await expect(page.getByRole('heading', { name: /^Logos/ })).toBeVisible();
  await expect.poll(() => api.requestsTo('GET', '/api/admin/media/page').at(-1)?.query.get('folderId')).toBe(FOLDER_LOGOS);

  const path = page.getByRole('navigation', { name: 'Folder path' });
  await path.getByRole('button', { name: 'Brand' }).click();
  await expect(page).toHaveURL(new RegExp(`folder=${data.FOLDER_BRAND}`));
  await expect(tile(page, 'Logos')).toBeVisible();

  // A step of the path is a place to drop things as well: the way out of a folder.
  await pointerDrag(file(page, 'logo.png'), path.getByRole('button', { name: 'All media' }));
  await expect.poll(() => api.requestsTo('POST', '/api/admin/media/move').at(-1)?.body)
    .toEqual({ ids: [data.ASSET_LOGO], folderId: null });
});

test('files and folders move without dragging too', async ({ page, api }) => {
  api.on('GET', '/api/admin/media/folders', NESTED);
  await page.goto('/media');

  await file(page, 'unfiled-shot.png').getByRole('button', { name: 'Select' }).click();
  await page.getByRole('button', { name: 'Move to' }).click();
  await page.getByRole('dialog', { name: 'Move 1 file to' }).getByRole('button', { name: 'Logos' }).click();
  await expect.poll(() => api.requestsTo('POST', '/api/admin/media/move').at(-1)?.body)
    .toEqual({ ids: [data.ASSET_LOOSE], folderId: FOLDER_LOGOS });

  await row(page, 'Brand').hover();
  await row(page, 'Brand').getByRole('button', { name: 'Actions' }).click();
  await page.getByRole('menuitem', { name: 'Move to…' }).click();
  const dialog = page.getByRole('dialog', { name: 'Move “Brand” to' });
  await expect(dialog.getByRole('button', { name: 'Logos' })).toBeDisabled();
  await dialog.getByRole('button', { name: 'Press kit' }).click();
  await expect.poll(() => api.requestsTo('POST', `/api/admin/media/folders/${data.FOLDER_BRAND}/move`).at(-1)?.body)
    .toEqual({ parentId: data.FOLDER_PRESS });
});

test('a new folder can be made inside another', async ({ page, api }) => {
  await page.goto('/media');
  await row(page, 'Brand').hover();
  await row(page, 'Brand').getByRole('button', { name: 'Actions' }).click();
  await page.getByRole('menuitem', { name: 'New folder inside' }).click();
  await page.getByRole('textbox', { name: 'Folder name' }).fill('Icons');
  await page.keyboard.press('Enter');
  await expect.poll(() => api.requestsTo('POST', '/api/admin/media/folders').at(-1)?.body)
    .toEqual({ name: 'Icons', parentId: data.FOLDER_BRAND });
  await expect(page.getByRole('textbox', { name: 'Folder name' })).toHaveCount(0);
});

test('Ctrl and Shift select files instead of opening them', async ({ page, api }) => {
  const many = Array.from({ length: 5 }, (_, i) => ({ ...data.MEDIA_ASSETS[1], id: `file-${i}`, fileName: `shot-${i}.png` }));
  api.on('GET', '/api/admin/media/page', { items: many, nextCursor: null, total: many.length });
  await page.goto('/media');

  const open = (i: number) => page.getByRole('button', { name: `shot-${i}.png`, exact: true });
  await open(1).click({ modifiers: ['ControlOrMeta'] });
  await expect(page.getByText('1 selected')).toBeVisible();
  await open(3).click({ modifiers: ['Shift'] });
  await expect(page.getByText('3 selected')).toBeVisible();
  await open(2).click({ modifiers: ['ControlOrMeta'] });
  await expect(page.getByText('2 selected')).toBeVisible();
  await expect(page.getByRole('dialog')).toHaveCount(0);
});

test('the list is searched, sorted and paged by the server', async ({ page, api }) => {
  const at = (i: number) => ({ ...data.MEDIA_ASSETS[1], id: `file-${i}`, fileName: `shot-${i}.png` });
  api.on('GET', '/api/admin/media/page', ({ query }) =>
    query.get('cursor') === 'next'
      ? { items: [at(2)], nextCursor: null, total: 2 }
      : { items: [at(1)], nextCursor: 'next', total: 2 });
  await page.goto('/media');
  await expect(page.getByText('shot-1.png')).toBeVisible();
  await page.getByRole('button', { name: 'Load more' }).click();
  await expect(page.getByText('shot-2.png')).toBeVisible();
  await expect(page.getByText('shot-1.png')).toBeVisible();

  await page.getByRole('combobox', { name: 'Sort by' }).click();
  await page.getByRole('option', { name: 'Largest first' }).click();
  await page.getByPlaceholder('Search by name…').fill('shot');
  await expect.poll(() => {
    const { query } = api.requestsTo('GET', '/api/admin/media/page').at(-1)!;
    return [query.get('sort'), query.get('dir'), query.get('search')];
  }).toEqual(['size', 'desc', 'shot']);

  // Rows instead of cards, and still so after a reload.
  await page.getByRole('button', { name: 'Show as a list' }).click();
  await page.reload();
  await expect(page.getByRole('button', { name: 'Show as a grid' })).toBeVisible();
  await expect(page.getByRole('combobox', { name: 'Sort by' })).toHaveText('Largest first');
});

test.describe('on a touch screen', () => {
  test.use({ hasTouch: true });
  test('a file held and dragged moves to a folder', async ({ page, api }) => {
    await page.goto('/media');
    await touchDrag(file(page, 'unfiled-shot.png'), tile(page, 'Press kit'));
    await expect.poll(() => api.requestsTo('POST', '/api/admin/media/move').at(-1)?.body)
      .toEqual({ ids: [data.ASSET_LOOSE], folderId: data.FOLDER_PRESS });
    expect(api.requestsTo('POST', '/api/admin/media/move')).toHaveLength(1);
  });
});

test('the page tour walks the library and can be left at any point', async ({ page }) => {
  await page.goto('/media');
  await expect(page.getByText('logo.png')).toBeVisible();

  await page.getByRole('button', { name: 'Show me around this page' }).click();

  const tour = page.getByRole('dialog', { name: 'Page tour' });
  await expect(tour).toBeVisible();
  await expect(tour.getByText('1 of 4')).toBeVisible();

  await tour.getByRole('button', { name: 'Next' }).click();
  await expect(tour.getByText('2 of 4')).toBeVisible();

  // Never forced: it is opt-in from a button and leaves on Escape.
  await page.keyboard.press('Escape');
  await expect(tour).toHaveCount(0);
});

test('without a Google app configured there is no Drive button', async ({ page, api }) => {
  await page.goto('/media');
  await expect(page.getByText('Drop files here or click to upload')).toBeVisible();

  await expect(page.getByRole('button', { name: 'Import from Google Drive' })).toHaveCount(0);
  expect(api.requestsTo('GET', '/api/admin/media/google-drive/config')).not.toHaveLength(0);
});

test('a file picked in Google Drive is queued for the server to import, not uploaded', async ({ page, api }) => {
  api.on('GET', '/api/admin/media/google-drive/config', { clientId: 'client', apiKey: 'key', appId: '123' });
  const GROUP = 'cccccccc-0000-0000-0000-000000000001';
  api.on('POST', '/api/admin/media/google-drive/import', { jobId: GROUP });
  // The import as the ledger tells it (ADR 0024): one file, halfway downloaded.
  const job = (over: Record<string, unknown>) => ({
    id: GROUP, tenantId: 't', tenantSlug: null, tenantName: null, parentId: null, kind: 'media.drive-import',
    lane: 'group', source: 'admin-api', titleKey: 'jobs.kinds.driveImport.title', params: { count: 1 },
    status: 'Running', done: 50, total: 100, stageKey: null, errorKey: null, errorDetail: null, linkPath: '/media',
    cancelable: false, cancelRequested: false, retryable: false, attempts: 0, maxAttempts: 3, actorUserId: null,
    createdAt: '2026-10-15T10:00:00Z', startedAt: null, finishedAt: '2026-10-15T10:00:05Z',
    updatedAt: '2026-10-15T10:00:05Z', seq: 4, result: null,
    origin: { actorKind: 'User', actorName: 'ana@example.test', service: null, traceId: null }, routine: false, links: [], ...over,
  });
  api.on('GET', `/api/admin/jobs/${GROUP}`, {
    job: job({}),
    children: [job({
      id: 'cccccccc-0000-0000-0000-000000000002', parentId: GROUP, kind: 'media.drive-file', lane: 'tenant',
      titleKey: 'jobs.kinds.driveFile.title', params: { name: 'beach.jpg' }, done: 1024, total: 2048,
      stageKey: 'jobs.stages.downloading',
    })],
  });

  // Google's scripts, faked: sign-in grants a token at once, and the picker "picks" one file
  // as soon as it is shown. What is under test is everything after Google hands over.
  for (const src of ['https://accounts.google.com/gsi/client', 'https://apis.google.com/js/api.js']) {
    await page.route(src, (route) => route.fulfill({ contentType: 'text/javascript', body: '' }));
  }
  await page.addInitScript(() => {
    const self = function (this: unknown) {
      return this;
    };
    const w = window as unknown as Record<string, unknown>;
    w.gapi = { load: (_: string, cb: () => void) => cb() };
    w.google = {
      accounts: {
        oauth2: {
          initTokenClient: (c: { callback: (r: object) => void }) => ({
            requestAccessToken: () => c.callback({ access_token: 'drive-token', expires_in: 3600 }),
          }),
        },
      },
      picker: {
        ViewId: { DOCS: 'all' },
        Feature: { MULTISELECT_ENABLED: 'multi', SUPPORT_DRIVES: 'drives' },
        Action: { PICKED: 'picked', CANCEL: 'cancel' },
        DocsView: class {
          setMimeTypes = self;
          setIncludeFolders = self;
          setSelectFolderEnabled = self;
          setEnableDrives = self;
          setOwnedByMe = self;
        },
        PickerBuilder: class {
          private cb: (r: object) => void = () => undefined;
          setAppId = self;
          setDeveloperKey = self;
          setOAuthToken = self;
          setOrigin = self;
          setLocale = self;
          setMaxItems = self;
          addView = self;
          enableFeature = self;
          setCallback(cb: (r: object) => void) {
            this.cb = cb;
            return this;
          }
          build() {
            const cb = this.cb;
            return {
              setVisible: () =>
                setTimeout(() => cb({ action: 'picked', docs: [{ id: 'drive-file-1', name: 'beach.jpg', sizeBytes: 2048 }] })),
              dispose: () => undefined,
            };
          }
        },
      },
    };
  });

  await page.goto('/media');
  await page.getByRole('button', { name: 'Import from Google Drive' }).click();

  await expect
    .poll(() => api.requestsTo('POST', '/api/admin/media/google-drive/import').length)
    .toBe(1);
  expect(api.requestsTo('POST', '/api/admin/media/google-drive/import')[0].body).toEqual({
    accessToken: 'drive-token',
    files: [{ id: 'drive-file-1', name: 'beach.jpg' }],
    folderId: null,
  });
  // The file's row follows the server's job, not a request this page is waiting on.
  await expect(page.getByTestId('drive-import').getByText('beach.jpg')).toBeVisible();
  // The bytes never pass through the browser: no multipart upload was made.
  expect(api.requestsTo('POST', '/api/admin/media')).toEqual([]);
});

test('a full library refuses an upload without sending it', async ({ page, api }) => {
  api.on('GET', '/api/admin/media/usage', { ...data.MEDIA_USAGE, quotaBytes: data.MEDIA_USAGE.totalBytes });

  await page.goto('/media');
  await expect(page.getByText('Storage is full.', { exact: false })).toBeVisible();

  await page.locator('input[type=file]').first().setInputFiles({
    name: 'more.png',
    mimeType: 'image/png',
    buffer: Buffer.from('not really a png'),
  });

  await expect(page.getByText('Not enough storage left', { exact: false })).toBeVisible();
  expect(api.requestsTo('POST', '/api/admin/media')).toHaveLength(0);
});

test('the detail dialog deletes an original that has a web copy', async ({ page, api }) => {
  await page.goto('/media');
  await page.locator('div.group').filter({ hasText: 'logo.png' }).first().getByRole('button').nth(1).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByRole('button', { name: 'Delete original' })).toBeVisible();

  await dialog.getByRole('button', { name: 'Delete original' }).click();
  // The console's own confirmation, not the browser's.
  await page.getByRole('button', { name: 'Confirm' }).click();

  await expect(page.getByText('Deleted 1 original, freed 20.0 KB')).toBeVisible();
  expect(api.requestsTo('POST', '/api/admin/media/delete-originals').at(-1)?.body).toEqual({ ids: [data.ASSET_LOGO] });
  // The asset itself stays: that is the whole difference from Delete.
  expect(api.requestsTo('POST', '/api/admin/media/delete')).toEqual([]);
});

test('the selection bar deletes only the originals that can go', async ({ page, api }) => {
  await page.goto('/media');
  await expect(page.getByText('logo.png')).toBeVisible();

  const checkboxes = page.getByRole('button', { name: 'Select', exact: true });
  for (let i = 0; i < data.MEDIA_ASSETS.length; i++) await checkboxes.nth(i).click({ force: true });
  await expect(page.getByText(`${data.MEDIA_ASSETS.length} selected`)).toBeVisible();

  // Two selected, one of them still without a web copy: the action counts and sends one.
  await page.getByRole('button', { name: 'Delete original', exact: true }).click();
  await page.getByRole('button', { name: 'Confirm' }).click();

  await expect
    .poll(() => api.requestsTo('POST', '/api/admin/media/delete-originals').length)
    .toBe(1);
  expect(api.requestsTo('POST', '/api/admin/media/delete-originals')[0].body).toEqual({ ids: [data.ASSET_LOGO] });
});

test('an audio file plays in the detail dialog, and its AAC copy downloads as .m4a', async ({ page, api }) => {
  api.on('GET', '/api/admin/media/:id', {
    id: data.ASSET_LOOSE, category: 'Audio', fileName: 'track.wav', contentType: 'audio/wav', status: 'Ready',
    sizeBytes: 52_555_216, folderId: null, createdAt: '2026-10-06T12:32:14Z', originalDeletedAt: null,
    canDeleteOriginal: true,
    variants: [
      { kind: 'peaks', sizeBytes: 3_200, contentType: 'application/json' },
      { kind: 'aac', sizeBytes: 5_120_000, contentType: 'audio/mp4' },
    ],
  });
  await page.goto('/media');
  await page.locator('div.group').filter({ hasText: 'unfiled-shot.png' }).first().getByRole('button').nth(1).click();
  const dialog = page.getByRole('dialog');

  await expect(dialog.locator('audio')).toHaveCount(1);
  // The waveform data is for the player, not a version anyone opens.
  await expect(dialog.getByRole('cell', { name: 'peaks', exact: false })).toHaveCount(0);
  await expect(dialog.getByRole('row').filter({ hasText: 'aac' })).toContainText('4.9 MB');

  const download = page.waitForEvent('download');
  await dialog.getByRole('row').filter({ hasText: 'aac' }).getByRole('button', { name: /download/i }).click();
  expect((await download).suggestedFilename()).toBe('track-aac.m4a');
});

test.describe('a member who may only look', () => {
  test.use({ grants: ['media:read'] });

  // Every way in needs media:write. A drop zone that only ever answers 403, with the Drive
  // button missing beside it, reads as a broken feature rather than a permission.
  test('sees the library without an upload area', async ({ page }) => {
    await page.goto('/media');
    await expect(page.getByText('logo.png')).toBeVisible();

    await expect(page.getByText('Drop files here or click to upload')).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Upload files' })).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'New folder' })).toHaveCount(0);
  });

  test('is not offered deleting an original', async ({ page }) => {
    await page.goto('/media');
    await page.locator('div.group').filter({ hasText: 'logo.png' }).first().getByRole('button').nth(1).click();
    await expect(page.getByRole('dialog').getByText('logo.png').first()).toBeVisible();

    await expect(page.getByRole('button', { name: 'Delete original' })).toHaveCount(0);
  });
});
