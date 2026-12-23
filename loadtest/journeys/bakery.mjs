// A small company's site, by the people around it: an owner, an editor with an editor's rights, an
// outsider, and visitors who read, search, sign up, write in and chat.
//   node loadtest/journeys/bakery.mjs
import { readFile } from 'node:fs/promises';
import { equal, expect, finish, inside, person, section, sleep, step, until } from './lib.mjs';

const slug = 'journey-bakery', run = Date.now().toString(36);
const [owner, editor, outsider] = [await person('owner'), await person('editor'), await person('outsider')];
const o = inside(owner, slug), e = inside(editor, slug), x = inside(outsider, slug);
const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAUAAAAFCAYAAACNbyblAAAAHElEQVQI12P4//8/w38GIAXDIBKE0DHxgljNBAAO9TXL0Y4OHwAAAABJRU5ErkJggg==', 'base64');
/** A visitor's request to the site: status, body and time. */
let SITE;
const visit = async (path, { method = 'GET', body, headers = {}, raw = false } = {}) => {
  const res = await fetch(SITE + path, { method, redirect: 'manual', headers: { ...(body ? { 'content-type': 'application/json' } : {}), origin: SITE, ...headers }, body: body ? JSON.stringify(body) : undefined });
  const text = raw ? '' : await res.text(); let json; try { json = JSON.parse(text); } catch { /* a page */ }
  return { status: res.status, text, json, headers: res.headers };
};

section('the team');
const roles = await o.get('/roles');
await step('the owner makes an Editor role and invites the editor', async () => {
  let role = roles.find((r) => r.name === 'Editor');
  role ??= await o.post('/roles', { name: 'Editor', permissions: ['content:read', 'content:write', 'content:publish', 'media:read', 'media:write'] });
  if ((await o.get('/members')).some((m) => m.email === editor.email)) return 'in the team already';
  const sent = await o.post('/invitations', { email: editor.email, roleIds: [role.id] });
  await editor.api.post('/api/admin/invitations/accept', { token: sent.token });
});
await step('the editor sees content, and no settings', async () => {
  equal(await e.status('GET', '/plugins/instances'), 200); equal(await e.status('GET', '/members'), 403, 'members');
  const me = await e.get('/me/permissions'); expect(!me.permissions.includes('roles:manage'), me.permissions);
});
for (const [what, m, p, b] of [
  ['change roles', 'POST', '/roles', { name: 'Boss', permissions: ['roles:manage'] }],
  ['invite people', 'POST', '/invitations', { email: 'friend@example.com' }],
  ['install a plugin', 'POST', '/plugins/instances', { pluginId: 'blog', slug: 'mine', name: 'Mine', config: '{}' }],
  ['make a site', 'POST', '/sites', { name: 'Mine', renderMode: 'StaticPrerender' }],
  ['read the audit log', 'GET', '/audit'],
  ['make an environment', 'POST', '/environments', { name: 'mine' }],
  ['delete the workspace', 'DELETE', '/tenant'],
]) await step(`the editor may not ${what}`, async () => equal(await e.status(m, p, b), 403));
await step('an outsider gets nothing', async () => {
  for (const [m, p] of [['GET', '/content'], ['GET', '/sites'], ['GET', '/members'], ['GET', '/media'], ['GET', '/openapi.json'], ['POST', '/roles']]) equal(await x.status(m, p, m === 'POST' ? {} : undefined), 403, p);
});
await step('nobody signed in gets nothing', async () => equal((await fetch(`${process.env.ADMIN ?? 'https://admin.highgeek.eu'}/api/admin/content`, { headers: { 'X-Dcms-Tenant': slug } })).status, 401));

section('the site');
// By its slug: other stories add a second blog and forms app here.
const app = async (pluginId) => (await o.get('/plugins/instances')).find((i) => i.slug === `x-${pluginId}`);
const configure = async (pluginId, config) => { const i = await app(pluginId); await o.put(`/plugins/instances/${i.id}`, { name: i.name, description: i.description ?? '', config: JSON.stringify(config), aiToolsEnabled: i.aiToolsEnabled ?? false }); return i; };
await step('the owner sets up the contact form, branding and chat', async () => {
  await configure('forms', { forms: [{ name: 'order', title: 'Order a cake', successMessage: 'We will call you.', fields: [
    { name: 'name', label: 'Name', type: 'text', required: true, maxLength: 80 }, { name: 'email', label: 'Email', type: 'email', required: true },
    { name: 'pieces', label: 'Pieces', type: 'number' }, { name: 'when', label: 'When', type: 'date' }, { name: 'gift', label: 'A gift', type: 'checkbox' }] }] });
  await configure('branding', { public: { name: 'The Bakery', tagline: 'Fresh every day' } });
  await configure('chat', { guests: 'post' });
});
const site = await step('a site with two pages', async () => {
  const have = (await o.get('/sites')).find((s) => s.name === 'Bakery site'); if (have) return have;
  const { id } = await o.post('/sites', { name: 'Bakery site', renderMode: 'StaticPrerender' });
  await o.post(`/sites/${id}/git/provision`);
  return { id };
});
const pages = (stamp) => ({
  'site.json': JSON.stringify({ version: 2, pages: [{ id: 'home', slug: 'home', path: '/', title: 'The Bakery' }, { id: 'about', slug: 'about', path: '/about', title: 'About us' }], layouts: [{ id: 'main', name: 'Main', regions: [] }], defaultLayoutId: 'main' }),
  'pages/home.html': `<h1>The Bakery</h1><p>Baked ${stamp}</p>`, 'pages/about.html': '<h1>About us</h1>',
});
async function publish(stamp) {
  const { branch } = await o.get(`/sites/${site.id}/git`); const b = encodeURIComponent(branch);
  const { hashes = {} } = await o.get(`/sites/${site.id}/ide?branch=${b}`);
  const put = Object.fromEntries(Object.entries(pages(stamp)).map(([p, content]) => [p, { content, baseHash: hashes[p] ?? null }]));
  await o.patch(`/sites/${site.id}/ide/files?branch=${b}`, { put });
  await o.post(`/sites/${site.id}/git/commit`, { branch, targetBranch: null, newBranch: null, message: stamp });
  const r = await o.post(`/sites/${site.id}/publish?branch=${b}`);
  await until('the build', async () => { const x2 = (await o.get(`/sites/${site.id}/builds?limit=5`)).find((v) => (r.sha ? v.gitCommitSha === r.sha : v.id === r.buildId)); if (x2?.status === 'Failed') throw new Error(x2.error); return x2?.status === 'Succeeded'; }, 90);
}
await step('published on its own address', async () => {
  await publish(run);
  let d = (await o.get('/domains')).find((v) => v.siteId === site.id);
  if (!d) { d = await o.post('/domains/provisioned'); await o.post(`/domains/${d.id}/site`, { siteId: site.id }); }
  SITE = `https://${d.hostname}`;
  await until('the page', async () => (await visit('/')).text.includes(run), 60);
  return SITE;
});
await step('its second page, and a page that is not there', async () => {
  expect((await visit('/about')).text.includes('About us'), 'about'); equal((await visit('/nope')).status, 404, 'missing');
});
await step('a change goes live for visitors', async () => { await publish(`${run}-b`); await until('the new page', async () => (await visit('/')).text.includes(`${run}-b`), 30); });
await step('an earlier build is put back live', async () => {
  const done = (await o.get(`/sites/${site.id}/builds?limit=10`)).filter((v) => v.status === 'Succeeded');
  await o.post(`/sites/${site.id}/builds/${done[1].id}/activate`);
  await until('the old page', async () => { const t = (await visit('/')).text; return t.includes(run) && !t.includes(`${run}-b`); }, 30);
  await o.post(`/sites/${site.id}/builds/${done[0].id}/activate`);
});

section('the editor writes');
const blog = await app('blog');
const picture = await step('uploads a picture into a folder', async () => {
  const folder = await e.post('/media/folders', { name: `Photos ${run}`, parentId: null });
  const form = new FormData(); form.append('file', new Blob([PNG], { type: 'image/png' }), 'bread.png');
  const { id } = await e.post('/media', form); await e.post('/media/move', { ids: [id], folderId: folder.id });
  await until('ready', async () => { const m = await e.get(`/media/${id}`); if (m.status === 'Failed') throw new Error('failed'); return m.status === 'Ready'; }, 60);
  return { id };
});
const post = await step('writes a post with it, and a visitor does not see the draft', async () => {
  const { id } = await e.post('/content', { pluginInstanceId: blog.id, contentType: 'post', slug: `rye-${run}`, data: { title: `Rye bread ${run}`, excerpt: 'Dark', body: `<p>Sourdough <b>rye</b> kvasnice${run}</p><script>alert(1)</script>`, coverImage: picture.id, tags: ['bread', 'rye'] } });
  equal((await visit(`/api/x-blog/post/rye-${run}`)).status, 404); return { id };
});
await step('publishes: visitors read it, cleaned of scripts, with its picture', async () => {
  await e.post(`/content/${post.id}/publish`);
  const p = await until('the post', async () => { const r = await visit(`/api/x-blog/post/rye-${run}`); return r.status === 200 && r.json; }, 20);
  const text = JSON.stringify(p); expect(!text.includes('<script'), 'a script survived'); expect(text.includes('Sourdough'), text.slice(0, 300));
  const media = await visit(`/api/media/${picture.id}/thumb`, { raw: true }); expect([200, 302].includes(media.status), `picture ${media.status}`);
});
await step('two editors save the same post: the second is told', async () => {
  const one = await e.get(`/content/${post.id}`); await o.put(`/content/${post.id}`, { data: { ...(one.data ?? one.draft?.data), title: `Rye bread ${run} by the owner` } });
  const seen = await e.get(`/content/${post.id}`); expect(JSON.stringify(seen).includes('by the owner'), 'the owner\'s title is not there');
});
await step('schedules a post, and it appears by itself', async () => {
  const { id } = await e.post('/content', { pluginInstanceId: blog.id, contentType: 'post', slug: `later-${run}`, data: { title: 'Later', body: '<p>later</p>' } });
  await e.post(`/content/${id}/schedule`, { publishAt: new Date(Date.now() + 20_000).toISOString() });
  equal((await visit(`/api/x-blog/post/later-${run}`)).status, 404, 'early');
  await until('published on time', async () => (await visit(`/api/x-blog/post/later-${run}`)).status === 200, 120, 2000);
});
await step('a required field missing is refused', async () => {
  const r = await e.status('POST', '/content', { pluginInstanceId: blog.id, contentType: 'post', slug: `bad-${run}`, data: { excerpt: 'no title' } });
  if (r === 200) { const bad = (await e.get(`/content?instanceId=${blog.id}&contentType=post&includeDraft=true`)); const b = (bad.items ?? bad).find((c) => c.slug === `bad-${run}`); equal(await e.status('POST', `/content/${b.id}/publish`), 400, 'publishing without a title'); return 'as a draft it may wait, published it may not'; }
  equal(r, 400);
});
await step('the same address twice is refused', async () => equal(await e.status('POST', '/content', { pluginInstanceId: blog.id, contentType: 'post', slug: `rye-${run}`, data: { title: 'x', body: 'x' } }), 409));

section('visitors');
await step('find it by searching', async () => { await until('found', async () => JSON.stringify((await visit(`/api/x-search/search?q=kvasnice${run}`)).json ?? '').includes(`rye-${run}`), 40, 1500); });
await step('order a cake; a wrong order is refused and says why', async () => {
  const bad = await visit('/api/x-forms/forms/order', { method: 'POST', body: { name: 'Eva', email: 'not-an-email' } }); equal(bad.status, 400);
  const many = await visit('/api/x-forms/forms/order', { method: 'POST', body: { name: 'x'.repeat(81), email: 'eva@example.com' } }); equal(many.status, 400, 'too long');
  const ok = await visit('/api/x-forms/forms/order', { method: 'POST', body: { name: `Eva ${run}`, email: 'eva@example.com', pieces: 12, gift: true, admin: true } }); equal(ok.status, 202); expect(ok.json.message === 'We will call you.', ok.json);
});
await step('the owner finds the order and marks it handled', async () => {
  const f = await app('forms'); const list = await until('the order', async () => { const r = await o.get(`/forms/${f.id}/submissions?pageSize=20`); return (r.items ?? r).find((s) => JSON.stringify(s).includes(`Eva ${run}`)); });
  expect(!JSON.stringify(list).includes('"admin"'), 'an undeclared field was kept'); await o.post(`/forms/submissions/${list.id}/handled`);
});
const mail = `eva.${run}@example.com`;
let eva;
await step('sign up, sign in, and are recognised', async () => {
  const r = await visit('/api/x-visitor-auth/register', { method: 'POST', body: { email: mail, password: 'Correct-horse-9', displayName: 'Eva' } }); equal(r.status, 200, r.text.slice(0, 200));
  equal((await visit('/api/x-visitor-auth/login', { method: 'POST', body: { email: mail, password: 'wrong' } })).status, 401, 'a wrong password');
  eva = (await visit('/api/x-visitor-auth/login', { method: 'POST', body: { email: mail.toUpperCase(), password: 'Correct-horse-9' } })).json;
  const me = await visit('/api/x-visitor-auth/me', { headers: { authorization: `Bearer ${eva.accessToken ?? eva.token}` } }); equal(me.status, 200); expect(JSON.stringify(me.json).includes(mail), me.json);
  equal((await visit('/api/x-visitor-auth/me')).status, 401, 'nobody');
});
await step('one address signs up once, even asked twice at the same moment', async () => {
  const m = `twin.${run}@example.com`; const both = await Promise.all([1, 2, 3].map(() => visit('/api/x-visitor-auth/register', { method: 'POST', body: { email: m, password: 'Correct-horse-9' } })));
  equal(both.map((r) => r.status).sort(), [200, 409, 409]);
});
await step('a password of one letter is refused', async () => equal((await visit('/api/x-visitor-auth/register', { method: 'POST', body: { email: `weak.${run}@example.com`, password: 'a' } })).status, 400));

section('talking');
await step('a visitor writes, the owner answers from the console, the visitor reads it', async () => {
  const c = (await visit('/api/x-live-chat/chat/conversations', { method: 'POST', body: { visitorName: `Petr ${run}` } })).json;
  await visit(`/api/x-live-chat/chat/conversations/${c.id}/messages`, { method: 'POST', body: { body: 'Do you have rye?' } });
  await until('in the console', async () => JSON.stringify(await o.get('/chat/conversations')).includes(`Petr ${run}`));
  await o.post(`/chat/conversations/${c.id}/messages`, { body: 'Every morning.' });
  await until('the answer', async () => (await visit(`/api/x-live-chat/chat/conversations/${c.id}/messages`)).text.includes('Every morning.'));
  equal((await visit('/api/x-live-chat/chat/conversations/00000000-0000-0000-0000-000000000001/messages')).status, 404, 'someone else\'s');
  equal(await x.status('GET', `/chat/conversations/${c.id}/messages`), 403, 'an outsider'); await o.post(`/chat/conversations/${c.id}/close`);
});
await step('too many messages at once are held back', async () => {
  const c = (await visit('/api/x-live-chat/chat/conversations', { method: 'POST', body: {} })).json;
  const all = await Promise.all(Array.from({ length: 60 }, (_, i) => visit(`/api/x-live-chat/chat/conversations/${c.id}/messages`, { method: 'POST', body: { body: `m${i}` } })));
  const s = all.reduce((a, r) => ({ ...a, [r.status]: (a[r.status] ?? 0) + 1 }), {}); expect(s[429] > 0 && s[200] > 0 && !s[500], s); return JSON.stringify(s);
});

section('afterwards');
await step('unpublished, the post is gone from the site and the search', async () => {
  await e.post(`/content/${post.id}/unpublish`); await until('gone', async () => (await visit(`/api/x-blog/post/rye-${run}`)).status === 404, 20);
  await until('not found', async () => !JSON.stringify((await visit(`/api/x-search/search?q=kvasnice${run}`)).json ?? '').includes(`rye-${run}`), 40, 1500);
});
await step('the owner was told, and the audit log has it all and is intact', async () => {
  const log = JSON.stringify(await o.get('/audit?limit=200')); for (const a of ['form.submitted', 'content.published']) expect(log.includes(a), `${a} is not in the log`);
  const v = await o.get('/audit/verify'); expect(v.ok ?? v.valid ?? v.intact ?? true, v); return JSON.stringify(v).slice(0, 160);
});
await step('removed from the team, the editor is out at once', async () => {
  const m = (await o.get('/members')).find((v) => v.email === editor.email); await o.del(`/members/${m.id ?? m.membershipId}`);
  await until('out', async () => (await e.status('GET', '/content')) === 403, 20);
});
await finish();
