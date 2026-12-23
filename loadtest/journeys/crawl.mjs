// Every screen of the console as one member sees it: opens, says something, and breaks nothing.
//   node loadtest/journeys/crawl.mjs <person> <workspace> [environment]
import { ADMIN, expect, finish, inside, open, person, section, shot, step } from './lib.mjs';

const [name = 'owner', slug = 'journey-bakery', environment] = process.argv.slice(2);
const who = await person(name);
const api = inside(who, slug, environment);
const nav = (await api.get('/navigation')).items;
const SETTINGS = ['general', 'members', 'roles', 'domains', 'ai', 'ai-usage', 'knowledge', 'audit', 'connections', 'usage', 'environments', 'api'].map((s) => `/settings/${s}`);
const pages = [...new Set([...nav.flatMap((i) => [i.to, ...(i.children ?? []).map((c) => c.to)]), ...SETTINGS, '/solutions/main', '/notifications', '/jobs', '/account', '/environments'])];

const views = [['desktop', 1280, 900, 'en'], ['phone', 360, 740, 'cs']];
for (const [view, width, height, lang] of views) {
  section(`${pages.length} screens as ${name}, ${view}, ${lang}`);
  const { page, trouble } = await open(who, { width, height });
  await page.evaluate(([t, e, l]) => {
    for (const s of [localStorage, sessionStorage]) { s.setItem('dcms.tenant', t); if (e) s.setItem(`dcms.environment:${t}`, e); }
    localStorage.setItem('i18nextLng', l); localStorage.setItem('dcms.lang', l);
  }, [slug, environment, lang]);
  const slow = [];
  for (const path of pages) await step(path, async () => {
    trouble.length = 0;
    const at = Date.now();
    await page.goto(ADMIN + path, { waitUntil: 'domcontentloaded' });
    await page.locator('main :is(h1, h2, h3):visible').first().waitFor({ timeout: 12_000 });
    await page.waitForLoadState('networkidle', { timeout: 12_000 }).catch(() => {});
    const ms = Date.now() - at; if (ms > 6000) slow.push(`${path} ${(ms / 1000).toFixed(1)} s`);
    const text = await page.locator('body').innerText();
    const wide = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
    const keys = [...new Set(text.match(/\b(?:nav|common|settings|sites|content|media|solutions|environments|lanes|plugins|apps|jobs|jobs\.kinds|deployments|members|roles|audit|usage|ai|knowledge)\.[a-zA-Z]+(?:\.[a-zA-Z]+)+\b/g) ?? [])].filter((k) => !/\.(ts|tsx|js|json|html|css|md)$/.test(k));
    const wrong = [
      ...trouble,
      ...(/something went wrong|could not be loaded|unexpected error|nepodařilo se načíst|něco se pokazilo/i.test(text) ? [`says: ${text.match(/.{0,60}(something went wrong|could not be loaded|unexpected error|nepodařilo se načíst|něco se pokazilo).{0,60}/i)[0]}`] : []),
      ...(wide > 1 ? [`${wide}px wider than the screen`] : []),
      ...(keys.length ? [`untranslated: ${keys.slice(0, 4).join(', ')}`] : []),
    ];
    if (wrong.length) { await shot(page, `${view}-${path.replace(/\W+/g, '-')}`); expect(false, wrong.slice(0, 4).join(' | ')); }
  });
  if (slow.length) console.log(`  slow: ${slow.join(', ')}`);
}
await finish();
