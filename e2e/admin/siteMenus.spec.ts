import { test, expect } from '../fixtures/test';
import { pointerDrag } from '../fixtures/dnd';
import { SITE, builderServer, doc, open, saved } from '../fixtures/visualSite';

/** Ordering a site's own menus from the Pages panel (ADR 0049), in both visual builders. */

const page = (id: string, title: string) =>
  doc({ schemaVersion: 1, id, title, root: { id: `${id}-root`, type: 'dcms.page', slots: { default: [{ id: `${id}-h`, type: 'dcms.heading', props: { text: title } }] } } });

test('the React builder saves its main menu in the order it was dragged into', async ({ page: tab, api }) => {
  await open(tab, api, {
    'dcms/app.json': doc({
      schemaVersion: 1,
      routes: [{ id: 'home', path: '/', page: 'home' }, { id: 'about', path: '/about', page: 'about' }],
      navigation: { main: [{ label: 'Home', to: '/' }, { label: 'About', to: '/about' }, { label: 'Shop', to: 'https://shop.example.com' }] },
    }),
    'dcms/pages/home.json': page('home', 'Home'),
    'dcms/pages/about.json': page('about', 'About'),
  });
  const labels = () => (JSON.parse(saved(api, 'dcms/app.json') ?? '{}') as { navigation?: { main: { label: string }[] } }).navigation?.main.map((i) => i.label);
  await tab.getByRole('tab', { name: 'Pages', exact: true }).click();
  const menu = tab.getByRole('list', { name: 'Main menu' });
  await expect(menu.getByRole('listitem')).toHaveCount(3);
  await pointerDrag(menu.getByRole('button', { name: 'Reorder Home' }), menu.getByRole('button', { name: 'Reorder Shop' }));
  await expect.poll(labels).toEqual(['About', 'Shop', 'Home']);
  await menu.getByRole('button', { name: 'Move Home up' }).click();
  await expect.poll(labels).toEqual(['About', 'Home', 'Shop']);
});

test('the page builder moves the links of the header itself, open on the canvas or not', async ({ page: tab, api }) => {
  const HEADER = 'regions/header.html';
  const link = (label: string, to: string) => `<a href="${to}">${label}</a>`;
  builderServer(api, {
    'site.json': JSON.stringify({
      version: 2,
      pages: [{ id: 'home', slug: 'home', path: '/', title: 'Home', seo: { title: 'Home' }, home: true }],
      regions: [{ id: 'header', slug: 'header', label: 'Header', placement: 'before' }],
      layouts: [{ id: 'default', label: 'Default', regions: ['header'], default: true }],
      settings: { lang: 'en', renderNav: false },
    }),
    'styles/global.css': '',
    'pages/home.html': '<h1>Welcome</h1>',
    'styles/pages/home.css': '',
    [HEADER]: `<header><nav data-dcms-nav="menu">${link('Home', '/')}${link('About', '/about')}${link('Shop', '/shop')}</nav></header>`,
  });
  api.on('GET', '/api/admin/sites/:id', { id: SITE, name: 'Acme', renderMode: 'StaticPrerender', slug: 'acme' });
  await tab.setViewportSize({ width: 1600, height: 950 });
  await tab.goto(`/sites/${SITE}`);
  const canvas = tab.frameLocator('iframe.gjs-frame');
  await expect(canvas.getByRole('heading', { name: 'Welcome' })).toBeVisible({ timeout: 30000 });
  const order = () => [...(saved(api, HEADER) ?? '').matchAll(/<a [^>]*>([^<]*)<\/a>/g)].map((m) => m[1]!.trim());

  await tab.getByRole('button', { name: 'Pages', exact: true }).click();
  const menu = tab.getByRole('list', { name: 'Header' });
  await pointerDrag(menu.getByRole('button', { name: 'Reorder Shop' }), menu.getByRole('button', { name: 'Reorder Home' }));
  await expect.poll(order).toEqual(['Shop', 'Home', 'About']);
  // The header around the page follows.
  await expect(canvas.getByRole('navigation').getByRole('link')).toHaveText(['Shop', 'Home', 'About']);

  // The same with the header itself open: the canvas takes the new order and does not write the old one back.
  await tab.getByRole('button', { name: 'Layout', exact: true }).click();
  await tab.getByRole('button', { name: 'Header', exact: true }).click();
  await expect(canvas.getByRole('heading', { name: 'Welcome' })).toHaveCount(0);
  await tab.getByRole('button', { name: 'Pages', exact: true }).click();
  await menu.getByRole('button', { name: 'Move Shop down' }).click();
  await expect(canvas.locator('nav a')).toHaveText(['Home', 'Shop', 'About']);
  await expect.poll(order).toEqual(['Home', 'Shop', 'About']);
});
