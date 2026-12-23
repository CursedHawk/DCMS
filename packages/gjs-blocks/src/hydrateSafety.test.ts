// @vitest-environment jsdom
import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { afterEach, expect, it, vi } from 'vitest';
import { previewHtml } from './preview';

/*
 * hydrate.js on a published Mode A page: whoever may write content must not get to run script on the
 * site, whatever field they write it in and however the page's author bound it.
 */

const here = dirname(fileURLToPath(import.meta.url));
const HYDRATE = readFileSync(resolve(here, '../../../src/Services/Dcms.SiteHost/Runtime/hydrate.js'), 'utf8');

afterEach(() => {
  vi.unstubAllGlobals();
  document.head.innerHTML = '';
  document.body.innerHTML = '';
});

const data = {
  title: 'Slide',
  linkUrl: 'java\nscript:alert(1)',
  file: ' javascript:alert(5)',
  body: '# Hello <b id="dcms-components">there</b> <img src=x onerror="alert(2)"><svg onload="alert(3)"></svg><a href="javascript:alert(4)" onclick="x()">go</a>',
};

async function render(type: string, template?: string, props: object = {}, fields: object = data): Promise<HTMLElement> {
  document.body.innerHTML = template
    ? `<script type="application/json" id="dcms-components">${JSON.stringify({ [type.slice(7)]: { template } })}</script>`
    : '';
  const el = document.createElement('div');
  el.setAttribute('data-dcms-component', type);
  el.setAttribute('data-dcms-props', JSON.stringify(props));
  el.setAttribute(
    'data-dcms-bindings',
    JSON.stringify([{ propPath: 'items', instanceSlug: 'x', query: { contentType: 'slide' } }]),
  );
  document.body.appendChild(el);
  vi.stubGlobal('fetch', vi.fn(async (url: string) =>
    new Response(JSON.stringify(url.startsWith('/api/x/') ? { items: [{ slug: 'a', data: fields }] } : {}), { status: 200 })));
  new Function(HYDRATE)();
  await vi.waitFor(() => expect(el.getAttribute('data-dcms-hydrated')).toBe('true'));
  return el;
}

it('links nowhere rather than to a script', async () => {
  const el = await render('PostList');
  expect(el.textContent).toContain('Slide');
  expect(el.querySelector('[href]')).toBeNull();
});

it('downloads and plays nothing that is a script', async () => {
  for (const type of ['DownloadList', 'AudioPlayer', 'VideoPlayer']) {
    expect((await render(type)).innerHTML).not.toContain('script:');
  }
});

it('asks for Markdown as HTML and shows it formatted, as words where a slot takes text', async () => {
  const body = '<h2>Bread</h2>\n<p>Rye &amp; <strong>wheat</strong> <a href="javascript:x()">go</a></p>';
  const article = await render('PostList', undefined, { layout: 'article' }, { title: 'a < b', body });
  expect(vi.mocked(fetch).mock.calls.map(([url]) => url)).toContain('/api/x/slide?render=html');
  expect(article.querySelector('.dcms-article-body')?.innerHTML).toBe('<h2>Bread</h2>\n<p>Rye &amp; <strong>wheat</strong> <a href="">go</a></p>');
  expect(article.innerHTML).toContain(previewHtml([{ slug: 'a', data: { title: 'a < b', body } }], { layout: 'article' }));
  expect((await render('PostList', undefined, {}, { title: 'a < b', body })).querySelector('.dcms-card-text')?.textContent).toBe('Bread Rye & wheat go');
  // Plain text that merely mentions a tag is still text.
  expect((await render('PostList', undefined, { layout: 'article' }, { body: 'Use <b> & co' })).querySelector('.dcms-article-body')?.textContent).toBe('Use <b> & co');
});

it('rebuilds an item bound as HTML from what rich text may have', async () => {
  const el = await render('custom:card', '<article><div data-dcms-bind="html:body"></div><a data-dcms-bind="href:linkUrl">x</a></article>');
  expect(el.innerHTML).toContain('# Hello <b>there</b> <img src="x"><a href="">go</a>');
  expect(el.innerHTML).not.toMatch(/onerror|onload|onclick|svg|script:|id=/i);
});
