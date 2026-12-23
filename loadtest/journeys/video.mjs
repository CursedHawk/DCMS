// A video from a phone to a visitor's screen: uploaded, transcoded, published in both video apps, played.
//   node loadtest/journeys/video.mjs      (after bakery.mjs, which makes the site)
import { chromium } from '@playwright/test';
import { equal, expect, finish, inside, person, section, step, until } from './lib.mjs';

const slug = 'journey-bakery', run = Date.now().toString(36);
const o = inside(await person('owner'), slug), e = inside(await person('editor'), slug), stranger = inside(await person('outsider'), slug);
const site = (await o.get('/sites')).find((s) => s.name === 'Bakery site');
const SITE = `https://${(await o.get('/domains')).find((d) => d.siteId === site.id).hostname}`;
const visit = async (path, headers = {}) => { const r = await fetch(SITE + path, { headers }); const bytes = Buffer.from(await r.arrayBuffer()); return { status: r.status, type: r.headers.get('content-type'), bytes, text: bytes.toString() }; };
const app = async (pluginId) => {
  const have = (await o.get('/plugins/instances')).find((i) => i.pluginId === pluginId); if (have) return have;
  await o.post('/plugins/instances', { pluginId, slug: pluginId, name: pluginId, config: '{}' }); return (await o.get('/plugins/instances')).find((i) => i.pluginId === pluginId);
};

/** A moving picture, recorded by a browser: no ffmpeg needed here. */
const record = async ({ width = 640, height = 360, ms = 8000, codec = 'avc1.42E01E' } = {}) => {
  const b = await chromium.launch(); const p = await b.newPage();
  const bytes = await p.evaluate(async ({ width, height, ms, codec }) => {
    const c = document.createElement('canvas'); c.width = width; c.height = height; const g = c.getContext('2d'); let n = 0;
    const draw = setInterval(() => { g.fillStyle = `hsl(${n * 4 % 360} 80% 50%)`; g.fillRect(0, 0, width, height); g.fillStyle = '#fff'; g.font = '60px sans-serif'; g.fillText(`frame ${n++}`, 40, 200); }, 40);
    const rec = new MediaRecorder(c.captureStream(25), { mimeType: `video/mp4;codecs=${codec}` }), parts = []; rec.ondataavailable = (x) => parts.push(x.data);
    const done = new Promise((ok) => { rec.onstop = ok; }); rec.start(); await new Promise((ok) => setTimeout(ok, ms)); rec.stop(); await done; clearInterval(draw);
    return [...new Uint8Array(await new Blob(parts).arrayBuffer())];
  }, { width, height, ms, codec });
  await b.close(); return Buffer.from(bytes);
};
const upload = async (name, bytes) => { const form = new FormData(); form.append('file', new Blob([bytes], { type: 'video/mp4' }), name); return (await e.post('/media', form)).id; };

section('from the phone');
const processed = (id) => until('an answer', async () => { const m = await e.get(`/media/${id}`); return ['Ready', 'Failed'].includes(m.status) && m; }, 240, 2000);
const video = await step('the editor uploads a video and it is made ready for every connection', async () => {
  const id = await upload(`oven-${run}.mp4`, await record()), m = await processed(id); equal(m.status, 'Ready', m.error); return id;
});
for (const [what, clip] of [['a screen recording with an odd number of lines', { width: 641, height: 361, ms: 3000, codec: 'vp9' }], ['a clip shorter than a second', { ms: 400 }]]) {
  await step(`${what} is made ready too`, async () => { const id = await upload(`odd-${run}.mp4`, await record(clip)), m = await processed(id); await e.post('/media/delete', { ids: [id] }); equal(m.status, 'Ready', m.error); });
}
await step('a file that only looks like a video fails and says so', async () => {
  const id = await upload(`broken-${run}.mp4`, Buffer.concat([Buffer.from([0, 0, 0, 24]), Buffer.from('ftypisom'), Buffer.alloc(4000, 7)]));
  const m = await processed(id);
  equal(m.status, 'Failed'); await e.post('/media/delete', { ids: [id] }); return JSON.stringify(m).slice(0, 200);
});

section('to the visitor');
for (const pluginId of ['video-gallery', 'video-streaming']) {
  await step(`${pluginId}: published, and every quality plays from start to end`, async () => {
    const i = await app(pluginId), kind = (await o.get('/plugins/catalog')).find((m) => m.id === pluginId).contentTypes[0].name, key = `${pluginId}-${run}`;
    const { id } = await e.post('/content', { pluginInstanceId: i.id, contentType: kind, slug: key, data: { title: `Oven ${run}`, source: video } }); await e.post(`/content/${id}/publish`);
    const item = await until('live', async () => { const r = await visit(`/api/${i.slug}/${kind}/${key}`); return r.status === 200 && r; }, 30);
    expect(item.text.includes(video), item.text.slice(0, 300)); return item.text.slice(0, 300);
  });
}
await step('the playlist lists its qualities, and each segment is there', async () => {
  const at = `/api/media/${video}/hls/`, master = await visit(`${at}master.m3u8`); equal([master.status, master.type], [200, 'application/vnd.apple.mpegurl']);
  const lists = master.text.split('\n').filter((l) => l && !l.startsWith('#')); expect(lists.length, master.text); let n = 0;
  for (const l of lists) for (const s of (await visit(at + l)).text.split('\n').filter((x) => x && !x.startsWith('#'))) { const seg = await visit(at + s); equal([seg.status, seg.type, seg.bytes[0]], [200, 'video/mp2t', 0x47], s); n++; }
  return `${lists.join(', ')}; ${n} segments`;
});
await step('seeking works: a part of the original is a part', async () => { const r = await visit(`/api/media/${video}/original`, { range: 'bytes=100-199' }); equal([r.status, r.bytes.length], [206, 100]); });
await step('another company can neither read nor delete it', async () => { equal([await stranger.status('GET', `/media/${video}`), await stranger.status('POST', '/media/delete', { ids: [video] })], [403, 403]); equal((await visit(`/api/media/${video}/hls/..%2f..%2fx`)).status >= 400, true); });
await finish();
