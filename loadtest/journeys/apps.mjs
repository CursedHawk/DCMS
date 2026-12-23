// Every content app filled in by an editor and read by a visitor, and a community chat run by a moderator.
//   node loadtest/journeys/apps.mjs      (after bakery.mjs, which makes the site)
import { equal, expect, finish, inside, person, rejoin, section, step, until } from './lib.mjs';

const slug = 'journey-bakery', run = Date.now().toString(36);
const editor = await person('editor'), o = inside(await person('owner'), slug), e = inside(editor, slug);
await rejoin(o, editor);
const instances = await o.get('/plugins/instances');
const site = (await o.get('/sites')).find((s) => s.name === 'Bakery site');
const SITE = `https://${(await o.get('/domains')).find((d) => d.siteId === site.id).hostname}`;
const visit = async (path, { method = 'GET', body, headers = {}, form } = {}) => {
  const res = await fetch(SITE + path, { method, redirect: 'manual', headers: { origin: SITE, ...(body ? { 'content-type': 'application/json' } : {}), ...headers }, body: form ?? (body ? JSON.stringify(body) : undefined) });
  const text = await res.text(); let json; try { json = JSON.parse(text); } catch { /* a file */ } return { status: res.status, text, json, type: res.headers.get('content-type') };
};

section('content apps');
/** Files a plugin's content is made of, as a phone or a recorder would make them. */
const wav = () => { const n = 16000, b = Buffer.alloc(44 + n * 2); b.write('RIFF', 0); b.writeUInt32LE(36 + n * 2, 4); b.write('WAVEfmt ', 8); b.writeUInt32LE(16, 16); b.writeUInt16LE(1, 20); b.writeUInt16LE(1, 22); b.writeUInt32LE(8000, 24); b.writeUInt32LE(16000, 28); b.writeUInt16LE(2, 32); b.writeUInt16LE(16, 34); b.write('data', 36); b.writeUInt32LE(n * 2, 40); for (let i = 0; i < n; i++) b.writeInt16LE(Math.round(8000 * Math.sin(i / 3)), 44 + i * 2); return b; };
const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==', 'base64');
const upload = async (name, type, bytes) => {
  const form = new FormData(); form.append('file', new Blob([bytes], { type }), name); const { id } = await e.post('/media', form);
  await until(`${name} ready`, async () => { const m = await e.get(`/media/${id}`); if (m.status === 'Failed') throw new Error(m.error ?? 'failed'); return m.status === 'Ready'; }, 90); return id;
};
const files = await step('the editor uploads a picture, a price list and a jingle', async () => ({
  image: await upload(`cake-${run}.png`, 'image/png', PNG), pdf: await upload(`prices-${run}.pdf`, 'application/pdf', Buffer.from('%PDF-1.4\n1 0 obj<</Type/Catalog>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF')), audio: await upload(`jingle-${run}.wav`, 'audio/wav', wav()),
}));
const title = `Item ${run}`;
for (const [pluginId, type, data] of [
  ['articles', 'article', { title, summary: 'Short', body: `# Hello\n\n**Fresh** bread`, tags: ['news'] }],
  ['events', 'event', { title, date: '2027-03-01T18:00:00Z', venue: 'The shop', description: '<p>Come</p>', genres: ['jazz'] }],
  ['roster', 'member', { name: title, role: 'Baker', bio: '<p>Bakes</p>', photo: files?.image }],
  ['carousel', 'slide', { title, image: files?.image, linkUrl: '/about', order: 1 }],
  ['image-gallery', null, { title, images: [{ mediaId: files?.image, caption: 'One' }] }],
  ['file-downloads', null, { title, asset: files?.pdf, category: 'Lists' }],
  ['audio-library', 'track', { title, artist: 'The bakers', source: files?.audio }],
]) {
  await step(`${pluginId}: written, published, read by a visitor, changed and withdrawn`, async () => {
    const i = instances.find((v) => v.pluginId === pluginId); expect(i, 'not installed');
    const kind = type ?? (await o.get('/plugins/catalog')).find((m) => m.id === pluginId).contentTypes[0].name; const at = `/api/${i.slug}/${kind}`, key = `${pluginId}-${run}`;
    const { id } = await e.post('/content', { pluginInstanceId: i.id, contentType: kind, slug: key, data });
    equal((await visit(`${at}/${key}`)).status, 404, 'the draft'); await e.post(`/content/${id}/publish`);
    const one = await until('live', async () => { const r = await visit(`${at}/${key}`); return r.status === 200 && r; }, 20);
    expect(one.text.includes(title), one.text.slice(0, 200)); expect(!one.text.includes('<script'), 'a script survived');
    const list = await until('listed', async () => { const r = await visit(at); return r.text.includes(key) && r; }, 20); equal(list.status, 200);
    for (const m of [...new Set(one.text.match(/\/(?:api|media)[^"'\s\\]*(?:media|file|download)[^"'\s\\]*/g) ?? [])].slice(0, 3)) equal((await visit(m)).status, 200, m);
    const changed = { ...data, [data.name ? 'name' : 'title']: `${title} new` }; await e.put(`/content/${id}`, { data: changed }); expect(!(await visit(`${at}/${key}`)).text.includes(`${title} new`), 'an unpublished change shows');
    await e.post(`/content/${id}/publish`); await until('the change', async () => (await visit(`${at}/${key}`)).text.includes(`${title} new`), 30);
    await e.post(`/content/${id}/unpublish`); await until('gone', async () => (await visit(`${at}/${key}`)).status === 404, 30); await e.del(`/content/${id}`);
  });
}
await step('odd questions get an answer, never a server error', async () => {
  const bad = []; for (const q of ['?limit=-1', '?limit=100000', '?limit=abc', '?offset=-5', '?page=0', "?tag='--", '?sort=nope', '?q=%00', `/${'x'.repeat(3000)}`, '/%2e%2e%2fetc', '/%00']) { const r = await visit(`/api/x-blog/post${q}`); if (r.status >= 500) bad.push(`${q.slice(0, 20)} ${r.status}`); }
  equal(bad, []);
});

section('community chat');
const chatApp = instances.find((i) => i.pluginId === 'chat').slug, mod = (p) => `/plugins/${chatApp}/_chat${p}`;
await o.put(`/plugins/instances/${instances.find((i) => i.pluginId === 'chat').id}`, { name: 'Chat', description: '', config: JSON.stringify({ guests: 'post', blockedWords: ['margarine'] }), aiToolsEnabled: false });
const chat = async (who, method, path, body) => visit(`/api/${chatApp}/chat${path}`, { method, body, headers: who ? { 'X-Dcms-Chat-Guest': who.token } : {} });
const open = await step('the owner opens a public channel for guests, and a private one', async () => {
  const pub = await o.post(mod('/channels'), { name: `hall-${run}`, kind: 'public', allowGuests: true }); const priv = await o.post(mod('/channels'), { name: `staff-${run}`, kind: 'private' }); return { pub: pub.id, priv: priv.id };
});
const guest = async (name) => { const r = await chat(null, 'POST', '/guest', { name }); expect(r.status === 200, `${r.status} ${r.text.slice(0, 200)}`); return { token: r.json.token, id: r.json.me.id, name }; };
const kim = await step('two guests take a nickname', () => guest(`Kim ${run}`)), lee = await guest(`Lee ${run}`).catch(() => null);
const said = await step('they talk; HTML stays text; a blocked word and an empty line are refused', async () => {
  const html = await chat(kim, 'POST', `/channels/${open.pub}/messages`, { body: '<img src=x onerror=alert(1)> hi' }); expect(html.status < 300, `${html.status} ${html.text.slice(0, 200)}`);
  equal((await chat(lee, 'POST', `/channels/${open.pub}/messages`, { body: 'I like Margarine' })).status, 400, 'blocked word'); equal((await chat(lee, 'POST', `/channels/${open.pub}/messages`, { body: '   ' })).status, 400, 'empty');
  const list = await chat(lee, 'GET', `/channels/${open.pub}/messages`); expect(list.text.includes('onerror'), list.text.slice(0, 200)); return html.json;
});
await step('a private channel is closed to guests: read, write and list', async () => {
  expect([403, 404].includes((await chat(kim, 'GET', `/channels/${open.priv}/messages`)).status), 'read'); expect([403, 404].includes((await chat(kim, 'POST', `/channels/${open.priv}/messages`, { body: 'hi' })).status), 'write'); expect(!(await chat(kim, 'GET', '/channels')).text.includes(open.priv), 'listed');
});
await step('one guest cannot change or remove another\'s words, nor moderate', async () => {
  const id = said.id ?? said.message?.id; for (const [m, p, b] of [['PATCH', `/messages/${id}`, { body: 'x' }], ['DELETE', `/messages/${id}`], ['GET', '/bans'], ['GET', '/reports'], ['POST', `/participants/${kim.id}/ban`, { days: 1 }], ['POST', '/channels', { name: 'mine', kind: 'public' }], ['DELETE', `/channels/${open.pub}`]]) { const s = (await chat(lee, m, p, b)).status; expect([401, 403, 404].includes(s), `${m} ${p}: ${s}`); }
});
await step('a reported message reaches the owner, who removes it and bans its writer', async () => {
  const id = said.id ?? said.message?.id; const r = await chat(lee, 'POST', `/messages/${id}/report`, { reason: 'Rude' }); 
  if (r.status < 300) { const reports = await o.get(mod('/reports')); expect(JSON.stringify(reports).includes(id), 'the report is missing'); } else expect([401, 403].includes(r.status), `report: ${r.status} ${r.text.slice(0, 100)}`);
  await o.del(mod(`/messages/${id}`)); expect(!(await chat(lee, 'GET', `/channels/${open.pub}/messages`)).text.includes('onerror'), 'it is still shown');
  await o.post(mod(`/participants/${kim.id}/ban`), { days: 1, reason: 'Rude' }); equal((await chat(kim, 'POST', `/channels/${open.pub}/messages`, { body: 'still here' })).status, 403, 'banned');
  await o.del(mod(`/participants/${kim.id}/ban`)); expect((await chat(kim, 'POST', `/channels/${open.pub}/messages`, { body: 'back' })).status < 300, 'let back in'); return `report ${r.status}`;
});
await step('slow mode, and a channel that is removed is gone', async () => {
  await o.patch(mod(`/channels/${open.pub}`), { slowModeSeconds: 30 }); const a = await chat(lee, 'POST', `/channels/${open.pub}/messages`, { body: 'one' }), b = await chat(lee, 'POST', `/channels/${open.pub}/messages`, { body: 'two' }); equal([a.status < 300, b.status], [true, 429]);
  await o.del(mod(`/channels/${open.pub}`)); await o.del(mod(`/channels/${open.priv}`)); equal((await chat(lee, 'GET', `/channels/${open.pub}/messages`)).status, 404);
});
await step('a flood of messages is slowed down, not passed on', async () => {
  const { id } = await o.post(mod('/channels'), { name: `flood-${run}`, kind: 'public', allowGuests: true }); const got = await Promise.all(Array.from({ length: 80 }, (_, n) => chat(lee, 'POST', `/channels/${id}/messages`, { body: `n${n}` }))); const by = {}; for (const r of got) by[r.status] = (by[r.status] ?? 0) + 1; await o.del(mod(`/channels/${id}`)); expect(!by[500] && by[429] > 0, by); return JSON.stringify(by);
});
await finish();
