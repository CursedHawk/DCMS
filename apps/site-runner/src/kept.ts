import { BASE, type Files } from './prepare';

/**
 * The site as it was last built, for the next opening: the same files show at once, with live data,
 * while the packages and the dev server start behind them. scripts/patch.mjs has the service worker
 * answer from here for a frame that was opened at KEPT_AT.
 */

export const CACHE = 'page';
/** The mark by which the service worker knows such a frame. */
export const KEPT_AT = `${BASE}?__kept`;
const KEY = '/page/key';
/** A site with more than this shows when its server is up, as at the first opening. */
const MOST = { files: 600, bytes: 40_000_000 };

const hex = (hash: ArrayBuffer) => Array.from(new Uint8Array(hash), (byte) => byte.toString(16).padStart(2, '0')).join('');
export const digest = async (content: string | Uint8Array): Promise<string> =>
  hex(await crypto.subtle.digest('SHA-256', typeof content === 'string' ? new TextEncoder().encode(content) : (content as Uint8Array<ArrayBuffer>)));

/** One name for exactly these files and the script the console puts in the page. */
export const nameOf = async (files: Files, script: string): Promise<string> =>
  digest((await Promise.all(Object.keys(files).sort().map(async (path) => `${path} ${await digest(files[path])}`))).concat(await digest(script)).join('\n'));

export const isKept = async (name: string): Promise<boolean> => (await (await caches.match(KEY, { cacheName: CACHE }))?.text()) === name;

/** What a page, a script or a stylesheet of the dev server loads: it writes every address in full. */
export function addressesIn(text: string): string[] {
  return [...new Set([...text.matchAll(new RegExp(`["'(](${BASE}[^"'()\\s\\\\<>\`$]*)["')]`, 'g'))].map((m) => m[1]))].filter((path) => path !== BASE);
}

/**
 * Asks the running server for the page and everything it loads, and keeps it under `name`. `loaded` is
 * what the open page has asked for besides, such as pictures; `still` says whether it is all still wanted.
 */
export async function keep(name: string, loaded: string[], still: () => boolean): Promise<void> {
  const found = new Map<string, Response>();
  const page = await fetch(BASE, { headers: { accept: 'text/html' } });
  if (!page.ok) return;
  const html = await page.text();
  // The mark is not part of the site's address: its router must not see it.
  const clean = `<script>history.replaceState(null, '', location.pathname)</script>`;
  found.set('/page/html', new Response(html.replace(/<head[^>]*>/i, (head) => head + clean), { headers: page.headers }));
  const inPage = [...new DOMParser().parseFromString(html, 'text/html').querySelectorAll('script[src], link[href]')].map((el) => new URL(el.getAttribute('src') ?? el.getAttribute('href')!, location.origin + BASE).href);
  const queue = [...inPage, ...addressesIn(html), ...loaded].map((to) => new URL(to, location.origin).href);
  let bytes = html.length;
  for (let href = queue.shift(); href; href = queue.shift()) {
    const { origin, pathname } = new URL(href);
    if (found.has(href) || origin !== location.origin || !pathname.startsWith(BASE)) continue;
    if (!still() || found.size > MOST.files || bytes > MOST.bytes) return;
    const response = await fetch(href);
    // A page with a part missing is not one to show.
    if (!response.ok) return;
    const body = await response.arrayBuffer();
    bytes += body.byteLength;
    found.set(href, new Response(body, { headers: response.headers }));
    if (/javascript|css/.test(response.headers.get('content-type') ?? '')) queue.push(...addressesIn(new TextDecoder().decode(body)).map((to) => location.origin + to));
  }
  if (!still()) return;
  await caches.delete(CACHE);
  const cache = await caches.open(CACHE);
  for (const [href, response] of found) await cache.put(href, response);
  await cache.put(KEY, new Response(name)); // Last: without it there is nothing kept.
}
