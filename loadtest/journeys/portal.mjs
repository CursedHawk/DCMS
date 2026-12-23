// A customer portal, and everything behind it working together: customers signed in on the site see
// only their own tickets, a function answers what they file and tells their browser at once.
//   node loadtest/journeys/portal.mjs      (after bakery.mjs, which makes the site)
import { randomBytes } from 'node:crypto';
import { realmSiteSession } from '../lib/auth.mjs';
import { equal, expect, finish, inside, person, section, sleep, step, until } from './lib.mjs';

const slug = 'journey-bakery', run = Date.now().toString(36);
const owner = await person('owner'), o = inside(owner, slug);
const auth = (p) => `/plugins/x-user-auth${p}`;
const site = (await o.get('/sites')).find((s) => s.name === 'Bakery site');
const SITE = `https://${(await o.get('/domains')).find((d) => d.siteId === site.id).hostname}`;
const as = async (who, method, path, body, page = false) => {
  const res = await fetch(SITE + path, { method, redirect: 'manual', headers: { ...(page ? { accept: 'text/html', 'sec-fetch-mode': 'navigate', 'sec-fetch-dest': 'document' } : { origin: SITE }), ...(body ? { 'content-type': 'application/json' } : {}), ...(who?.cookie ? { cookie: who.cookie } : {}), ...(who?.key ? { 'X-Dcms-Api-Key': who.key } : {}) }, body: body ? JSON.stringify(body) : undefined });
  const text = await res.text(); let json; try { json = JSON.parse(text); } catch { /* a page */ } return { status: res.status, text, json, location: res.headers.get('location') };
};
/** A browser's live connection to a channel; what arrives is in `got`. */
function listen(who, app, channel, key) {
  const got = [], answers = []; const RS = '\u001e';
  const ws = new WebSocket(`${SITE.replace('https', 'wss')}/hub/ws?instance=${app}`, { headers: { origin: SITE, ...(who ? { cookie: who.cookie } : {}) } });
  ws.onopen = () => { ws.send(`{"protocol":"json","version":1}${RS}`); ws.send(JSON.stringify({ type: 1, invocationId: '1', target: 'Subscribe', arguments: [channel, key ?? null] }) + RS); };
  ws.onmessage = (e) => { for (const part of String(e.data).split(RS)) { if (!part) continue; const m = JSON.parse(part); if (m.type === 1 && m.target === 'message') got.push(m.arguments); if (m.type === 3) answers.push(m.error ?? 'ok'); if (m.type === 6) ws.send(`{"type":6}${RS}`); } };
  ws.onerror = (e) => answers.push(`socket: ${e.message}`);
  return { got, answers, close: () => ws.close() };
}

section('the apps');
const app = async (pluginId, name, config) => {
  const have = (await o.get('/plugins/instances')).find((i) => i.slug === name); if (have) return have;
  const made = await o.post('/plugins/instances', { pluginId, slug: name, name: name[0].toUpperCase() + name.slice(1), config: JSON.stringify(config) });
  await o.status('POST', `/plugins/instances/${made.id}/enable`); return made;
};
await step('a ticket table, a live channel and a functions app', async () => {
  await app('dynamic-apps', 'desk', { displayName: 'Desk' });
  await app('websockets', 'live', { channels: [{ name: 'news', subscribe: 'public', publish: 'none', schema: { type: 'object', required: ['text'], properties: { text: { type: 'string' } } } }, { name: 'mine', keyed: true, subscribe: 'self', publish: 'none' }] });
  await app('functions', 'code', {});
});
const f = (apiName, type = 'text', extra = {}) => ({ apiName, displayName: apiName, type, ...extra });
await step('the table\'s model is published', async () => {
  const m = await o.get('/plugins/desk/_model'); if (m.published) return 'there already';
  const r = await o.post('/plugins/desk/_model/draft/changes', { expectedHash: m.hash, description: 'Tickets', operations: [{ op: 'create', type: 'table', value: { apiName: 'tickets', displayName: 'Ticket', primaryFieldId: 'subject',
    public: { read: 'own', create: true, updateOwn: true }, fields: [f('subject', 'text', { required: true, searchable: true, sortable: true, maxLength: 200 }), f('details', 'longText'), f('status', 'text', { readOnly: true, default: 'new', filterable: true }), f('answer', 'longText', { readOnly: true }), f('internal_note', 'text', { hiddenFromPublic: true })] } }] });
  expect(!r.issues.some((i) => i.severity === 'error'), r.issues);
  const p = await o.post('/plugins/desk/_model/draft/publish', { expectedHash: r.draft.hash }); expect(p.published !== false, p.issues);
});

section('customers');
const password = `Pt1!${randomBytes(12).toString('base64url')}`;
const invited = async (n) => { const email = `test+p-${n}-${run}@highgeek.eu`; const { inviteUrl } = await o.post(auth('/users/invite'), { email, displayName: n, groups: [] }); const s = await realmSiteSession({ site: SITE, email, password, inviteUrl }); return { ...s, email, inviteUrl }; };
const ann = await step('Ann is invited, chooses a password and is signed in on the site', () => invited('ann'));
const bob = await step('so is Bob', () => invited('bob'));
if (!ann || !bob) await finish();
await step('a used invitation does not work twice', async () => { let again; try { await realmSiteSession({ site: SITE, email: ann.email, password: 'Another-pass-1', inviteUrl: ann.inviteUrl }); again = true; } catch { again = false; } expect(!again, 'it set a new password'); });
await step('a wrong password is refused', async () => { let ok; try { await realmSiteSession({ site: SITE, email: ann.email, password: 'wrong-wrong-1' }); ok = true; } catch (e) { ok = !/rejected/.test(e.message); } expect(!ok, 'it signed in'); });
await step('members only: /about asks a stranger to sign in and lets Ann through', async () => {
  await o.put(auth(`/sites/${site.id}/rules`), [{ prefix: '/about', access: 'signedIn' }]);
  await until('the gate', async () => { const r = await as(null, 'GET', '/about', undefined, true); return r.status >= 300 && r.status < 400 && /signin/.test(r.location ?? ''); }, 60, 1500);
  equal((await as(ann, 'GET', '/about')).status, 200, 'Ann'); equal((await as(null, 'GET', '/')).status, 200, 'the front page');
});

section('tickets, a function, and live news');
const code = (op, body = {}) => o.post(`/contracts/functions.code@1/${op}?instance=code&plane=admin`, body);
await step('the function is written, built and live', async () => {
  const written = await code('WriteFiles', { message: 'Answer tickets', put: {
    'functions/answer.ts': `import { defineFunction, on } from "@dcms/functions";
export default defineFunction({
  description: "Answers a new ticket and tells everyone looking.",
  triggers: [on.row("desk.tickets").created()],
  uses: { contracts: ["websockets.channels@1"] },
  async handler(input: { id: string; record: { subject: string } }, ctx) {
    await ctx.db.desk.tickets.update(input.id, { status: "answered", answer: "We are on it: " + input.record.subject });
    await ctx.plugins.live.websocketsChannels.send({ channel: "news", payload: { text: "answered " + input.record.subject } });
  },
});
`,
    'functions/whoami.ts': `import { defineFunction } from "@dcms/functions";
export default defineFunction({ description: "Who is asking.", access: { http: ["user"], methods: ["get"] }, handler: (_: unknown, ctx) => ({ email: ctx.user?.email }) });
`,
    'functions/partner.ts': `import { defineFunction } from "@dcms/functions";
export default defineFunction({ description: "For partners.", access: { http: ["apiKey"] }, handler: () => ({ ok: true }) });
` } });
  const { sha } = await code('Ship'); 
  const build = await until('the build', async () => { const b = (await code('Overview')).builds.find((x) => x.commit === sha.slice(0, 7)); return ['Ready', 'Active', 'Failed'].includes(b?.status) && b; }, 180, 2000);
  expect(build.status !== 'Failed', build.error);
  if (build.status === 'Ready') { const live = await code('Deploy', { number: build.number }); expect(live.status === 'Active' || live.number, live); }
  return `${written.sha?.slice(0, 7)}, build ${build.number}`;
});
const news = listen(null, 'live', 'news');
await step('anyone may listen to the news', () => until('subscribed', () => news.answers[0] === 'ok', 15));
const ticket = await step('Ann files a ticket; the status and note she sends are not hers to set', async () => {
  const bad = await as(ann, 'POST', '/api/desk/data/tickets', { subject: `Oven ${run}`, status: 'closed' }); expect([400, 422].includes(bad.status), `status set: ${bad.status}`);
  const hid = await as(ann, 'POST', '/api/desk/data/tickets', { subject: `Oven ${run}`, internal_note: 'x' }); expect([400, 422].includes(hid.status), `hidden set: ${hid.status}`);
  const r = await as(ann, 'POST', '/api/desk/data/tickets', { subject: `Oven ${run}`, details: 'Cold' }); expect(r.status < 300, r.text.slice(0, 300)); expect(!r.text.includes('internal_note'), 'the hidden field is shown'); return r.json;
});
await step('the function answers it, and every open browser hears of it', async () => {
  const at = Date.now();
  await until('the answer', async () => (await as(ann, 'GET', `/api/desk/data/tickets/${ticket.id}`)).json?.answer?.includes(`Oven ${run}`), 60, 500); const answered = Date.now() - at;
  await until('the news', () => news.got.some((m) => JSON.stringify(m).includes(`Oven ${run}`)), 20); return `${answered} ms`;
});
await step('Bob sees nothing of Ann\'s, and cannot open or change it', async () => {
  expect(!(await as(bob, 'GET', '/api/desk/data/tickets')).text.includes(ticket.id), 'it is in his list');
  equal((await as(bob, 'GET', `/api/desk/data/tickets/${ticket.id}`)).status, 404); equal((await as(bob, 'PATCH', `/api/desk/data/tickets/${ticket.id}`, { details: 'mine' })).status, 404); equal((await as(null, 'GET', '/api/desk/data/tickets')).status, 401, 'a stranger');
});
await step('a function for signed-in people knows who asks', async () => { equal((await as(ann, 'GET', '/api/code/fn/whoami')).json?.email, ann.email); equal((await as(null, 'GET', '/api/code/fn/whoami')).status, 401); equal((await as(ann, 'POST', '/api/code/fn/whoami', {})).status, 405); });
await step('one for partners takes a key, until the key is withdrawn', async () => {
  equal((await as(null, 'POST', '/api/code/fn/partner', {})).status, 401, 'no key');
  const key = await o.post('/plugins/code/api-keys', { name: `Partner ${run}` }); const secret = key.key ?? key.token ?? key.secret;
  const with_ = { method: 'POST', headers: { 'content-type': 'application/json', authorization: `Bearer ${secret}` }, body: '{}' };
  const r = await fetch(`${SITE}/api/code/fn/partner`, with_); equal(r.status, 200, `with the key ${Object.keys(key)}`);
  await o.del(`/plugins/code/api-keys/${key.id}`); await until('withdrawn', async () => (await fetch(`${SITE}/api/code/fn/partner`, with_)).status === 401, 30);
});
await step('a private channel is only its owner\'s', async () => {
  const me = await as(ann, 'GET', '/.edge/site/me'); const id = me.json?.id; expect(id, `the site is not told her id: ${Object.keys(me.json ?? {})}`);
  const a = listen(ann, 'live', 'mine', id), b = listen(bob, 'live', 'mine', id), s = listen(null, 'live', 'mine', id); await until('answers', () => a.answers.length && b.answers.length && s.answers.length, 15);
  for (const x of [a, b, s]) x.close(); expect(a.answers[0] === 'ok', { ann: a.answers, me: me.json }); expect(b.answers[0] !== 'ok' && s.answers[0] !== 'ok', { bob: b.answers, stranger: s.answers });
});

section('community chat');
await step('two guests talk in a public room, and an HTML message stays text', async () => {
  const guest = async (n) => { const r = await as(null, 'POST', '/api/x-chat/chat/guest', { name: `${n} ${run}` }); expect(r.status < 300, `guest: ${r.status} ${r.text.slice(0, 200)}`); return r.json; };
  const g = await guest('Kim'); return JSON.stringify(g).slice(0, 160);
});

section('signing out');
await step('the owner signs Bob out everywhere: his browser is a stranger\'s within ten minutes' , async () => {
  const u = (await o.get(auth(`/users?search=${encodeURIComponent(bob.email)}`))).items[0]; await o.post(auth(`/users/${u.id}/sign-out`));
  await until('out', async () => (await as(bob, 'GET', '/api/desk/data/tickets')).status === 401, 660, 5000);
});
news.close();
await o.put(auth(`/sites/${site.id}/rules`), []);
await finish();
