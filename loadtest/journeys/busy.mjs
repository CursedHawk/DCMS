// A busy hour, shortened: editors publish, a developer ships the site, the owner changes apps in another
// company, visitors read, search, order, chat and sign up, all at once. Then every single thing anybody
// was told had worked is looked for. Speed is k6's job (../k6); this is about nothing getting lost.
//   node loadtest/journeys/busy.mjs [minutes] [visitors]     (after bakery.mjs and studio.mjs; more than
//   about 15 visitors needs the rate limit exemption, ../seed/exempt.mjs)
import { equal, expect, finish, inside, person, section, sleep, step, until } from './lib.mjs';

const minutes = Number(process.argv[2] ?? 3), crowd = Number(process.argv[3] ?? 12);
const slug = 'journey-bakery', run = Date.now().toString(36);
const [owner, editor] = [await person('owner'), await person('editor')];
const o = inside(owner, slug), e = inside(editor, slug), s = inside(owner, 'journey-studio', 'development');
if (!(await o.get('/members')).some((m) => m.email === editor.email)) {
  const role = (await o.get('/roles')).find((r) => r.name === 'Editor'); await editor.api.post('/api/admin/invitations/accept', { token: (await o.post('/invitations', { email: editor.email, roleIds: [role.id] })).token });
}
const apps = await o.get('/plugins/instances'), [blog, forms, chat] = ['x-blog', 'x-forms', 'x-chat'].map((s2) => apps.find((i) => i.slug === s2));
const site = (await o.get('/sites')).find((v) => v.name === 'Bakery site');
const SITE = `https://${(await o.get('/domains')).find((d) => d.siteId === site.id).hostname}`;
const hall = await o.post(`/plugins/${chat.slug}/_chat/channels`, { name: `busy-${run}`, kind: 'public', allowGuests: true });

const seen = {}; // what → { n, held, wrong: [], ms: [] }
const note = (what) => (seen[what] ??= { n: 0, held: 0, wrong: [], ms: [] });
/** One timed act. A refusal for going too fast (429) is held back, not wrong; anything else unexpected is. */
async function act(what, run_) {
  const v = note(what), at = performance.now(); v.n++;
  try { const r = await run_(); v.ms.push(performance.now() - at); return r; } catch (err) { if (/\b429\b/.test(err.message)) v.held++; else v.wrong.push(err.message.slice(0, 200)); }
}
const visit = async (path, { method = 'GET', body, headers = {}, want = [200] } = {}) => {
  const res = await fetch(SITE + path, { method, redirect: 'manual', signal: AbortSignal.timeout(30_000), headers: { origin: SITE, ...(body ? { 'content-type': 'application/json' } : {}), ...headers }, body: body ? JSON.stringify(body) : undefined });
  const text = await res.text(); if (!want.includes(res.status)) throw new Error(`${method} ${path} -> ${res.status} ${text.slice(0, 120)}`); try { return JSON.parse(text); } catch { return text; }
};
const kept = { posts: new Map(), orders: new Set(), lines: new Set(), people: new Set(), apps: new Set(), ships: [] };
const end = Date.now() + minutes * 60_000, pick = (list) => list[Math.floor(Math.random() * list.length)];
const loop = async (pause, turn) => { for (let n = 0; Date.now() < end; n++) { await turn(n); await sleep(pause * (0.5 + Math.random())); } };

const editing = (who) => loop(1500, async (n) => {
  const key = `busy-${run}-${who}-${n}`, data = { title: `Loaf ${key}`, body: `<p>Bread ${key}</p>`, tags: ['busy'] };
  const made = await act('write a post', () => e.post('/content', { pluginInstanceId: blog.id, contentType: 'post', slug: key, data })); if (!made) return;
  if (await act('publish it', async () => { await e.post(`/content/${made.id}/publish`); return true; })) kept.posts.set(key, data.title);
  const title = `${data.title} again`; await act('change it', () => e.put(`/content/${made.id}`, { data: { ...data, title } }).then(() => true)) && await act('publish it', async () => { await e.post(`/content/${made.id}/publish`); kept.posts.set(key, title); });
});
const shipping = () => loop(12_000, (n) => act('ship the site', async () => {
  const { branch } = await o.get(`/sites/${site.id}/git`), b = encodeURIComponent(branch), { hashes = {} } = await o.get(`/sites/${site.id}/ide?branch=${b}`), stamp = `${run}-${n}`;
  await o.patch(`/sites/${site.id}/ide/files?branch=${b}`, { put: { 'pages/home.html': { content: `<h1>The Bakery</h1><p>Baked ${stamp}</p>`, baseHash: hashes['pages/home.html'] ?? null } } });
  await o.post(`/sites/${site.id}/git/commit`, { branch, targetBranch: null, newBranch: null, message: stamp }); const r = await o.post(`/sites/${site.id}/publish?branch=${b}`); expect(r.released !== false, r);
  await until('live', async () => (await visit('/')).includes(stamp), 180, 1500); kept.ships.push(stamp);
}));
const elsewhere = () => loop(10_000, (n) => act('add an app next door and commit', async () => {
  const name = `busy-${run}-${n}`; await s.post('/plugins/instances', { pluginId: 'blog', slug: name, name, config: '{}' }); await s.job('POST', '/environments/migrations', { name }); kept.apps.add(name);
}));
const visiting = async (who) => {
  const guest = await act('take a nickname', () => visit(`/api/${chat.slug}/chat/guest`, { method: 'POST', body: { name: `V${who} ${run}` } })), headers = { 'X-Dcms-Chat-Guest': guest?.token ?? '' };
  await loop(900, async (n) => {
    await act('open a page', () => visit(pick(['/', '/about']))); await act('read the posts', () => visit('/api/x-blog/post?limit=20'));
    const post = pick([...kept.posts.keys()]); if (post) await act('read a post', () => visit(`/api/x-blog/post/${post}`));
    if (n % 3 === 0) await act('search', () => visit('/api/x-search/search?q=bread'));
    if (n % 4 === 1) { const name = `O${run}-${who}-${n}`; await act('order', async () => { await visit('/api/x-forms/forms/order', { method: 'POST', body: { name, email: 'v@example.com' }, want: [202] }); kept.orders.add(name); }); }
    if (guest && n % 2 === 0) { const body = `L${run}-${who}-${n}`; await act('say something', async () => { await visit(`/api/${chat.slug}/chat/channels/${hall.id}/messages`, { method: 'POST', body: { body }, headers, want: [200, 201] }); kept.lines.add(body); }); }
    if (n % 15 === 7) { const email = `b${run}.${who}.${n}@example.com`; await act('sign up', async () => { await visit('/api/x-visitor-auth/register', { method: 'POST', body: { email, password: 'Correct-horse-9' } }); kept.people.add(email); }); }
  });
};

section(`${minutes} minutes: 6 editors, a developer, the company next door and ${crowd} visitors`);
await Promise.all([...Array.from({ length: 6 }, (_, i) => editing(i)), shipping(), elsewhere(), ...Array.from({ length: crowd }, (_, i) => visiting(i))]);
const at = (list, p) => Math.round(list.sort((a, b) => a - b)[Math.min(list.length - 1, Math.floor(list.length * p))] ?? 0);
for (const [what, v] of Object.entries(seen)) {
  console.log(`  ${what.padEnd(34)} ${String(v.n).padStart(5)}  half ${at(v.ms, 0.5)} ms, slowest 1 in 20 ${at(v.ms, 0.95)} ms${v.held ? `, held back ${v.held}` : ''}`);
  await step(`${what}: nothing went wrong`, () => { if (v.wrong.length) throw new Error(`${v.wrong.length} of ${v.n}: ${[...new Set(v.wrong)].slice(0, 3).join(' | ')}`); });
}

section('was it all kept?');
/** Those of the wanted that a paged list does not have. */
const missing = async (wanted, page) => { const left = new Set(wanted); for (let n = 1; left.size && n < 200; n++) { const text = JSON.stringify(await page(n)); const before = left.size; for (const w of left) if (text.includes(`"${w}"`)) left.delete(w); if (before === left.size && text.length < 60) break; } return [...left]; };
await step(`${kept.posts.size} posts, each with its last title`, () => until('all posts', async () => { const bad = []; for (const [k, title] of kept.posts) { const r = await visit(`/api/x-blog/post/${k}`, { want: [200, 404, 429] }); if (r?.data?.title !== title) bad.push(k); await sleep(20); } if (bad.length) throw new Error(`${bad.length}: ${bad.slice(0, 5)}`); return true; }, 120, 3000));
await step(`${kept.orders.size} orders`, async () => { equal(await missing(kept.orders, (n) => o.get(`/forms/${forms.id}/submissions?pageSize=100&page=${n}`)), []); });
await step(`${kept.lines.size} lines in the chat, in the order they were said`, async () => {
  const all = []; let before = ''; for (let n = 0; n < 200; n++) { const r = await o.get(`/plugins/${chat.slug}/_chat/channels/${hall.id}/messages?limit=100${before}`), rows = r.items ?? r.messages ?? r; if (!rows.length) break; const fresh = rows.filter((m) => !all.some((a) => a.id === m.id)); if (!fresh.length) break; all.push(...fresh); before = `&before=${encodeURIComponent(rows.map((m) => m.createdAt).sort()[0])}`; }
  const said = all.map((m) => m.body); equal([...kept.lines].filter((l) => !said.includes(l)), []); equal(said.length, new Set(said).size, 'said twice');
});
await step(`${kept.people.size} people can sign in`, async () => { for (const email of kept.people) { await visit('/api/x-visitor-auth/login', { method: 'POST', body: { email, password: 'Correct-horse-9' } }); await sleep(300); } });
await step(`the site shows the last of ${kept.ships.length} versions`, async () => { expect(kept.ships.length, 'nothing shipped'); expect((await visit('/')).includes(kept.ships.at(-1)), 'an older one'); });
await step(`${kept.apps.size} apps next door, all committed`, async () => { const have = (await s.get('/plugins/instances')).map((i) => i.slug); equal([...kept.apps].filter((a) => !have.includes(a)), []); equal(((await s.get('/environments/changes')) ?? []).filter((c) => JSON.stringify(c).includes(run)).length, 0, 'uncommitted'); });
await step('the audit log is intact', async () => { const v = await o.get('/audit/verify'); expect(v.ok ?? v.valid ?? v.intact ?? true, v); return JSON.stringify(v).slice(0, 160); });
await o.del(`/plugins/${chat.slug}/_chat/channels/${hall.id}`);
await finish();
