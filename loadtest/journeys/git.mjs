// A developer who works in their own editor: clones the site, pushes, meets a colleague's change, and
// who may and may not reach the code at all.
//   node loadtest/journeys/git.mjs      (after bakery.mjs, which makes the site)
import { execFile } from 'node:child_process';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { equal, expect, finish, inside, person, section, step, until } from './lib.mjs';

const slug = 'journey-bakery', run = Date.now().toString(36), work = await mkdtemp(join(tmpdir(), 'journey-git-'));
const [owner, dev, editor, outsider] = [await person('owner'), await person('reviewer'), await person('editor'), await person('outsider')];
const o = inside(owner, slug), d = inside(dev, slug);
const site = (await o.get('/sites')).find((s) => s.name === 'Bakery site'), at = `/sites/${site.id}`;
/** git as `who`. The password travels in the environment, never in the address or the arguments. */
const git = (who, cwd, ...args) => new Promise((done) => execFile('git', args, {
  cwd, timeout: 60_000,
  env: { ...process.env, GIT_TERMINAL_PROMPT: '0', GIT_CONFIG_GLOBAL: '/dev/null', GIT_AUTHOR_NAME: who.name, GIT_AUTHOR_EMAIL: who.email, GIT_COMMITTER_NAME: who.name, GIT_COMMITTER_EMAIL: who.email,
    GIT_CONFIG_COUNT: '1', GIT_CONFIG_KEY_0: 'http.extraHeader', GIT_CONFIG_VALUE_0: `Authorization: Basic ${Buffer.from(`${who.email}:${who.password}`).toString('base64')}` },
}, (e, out, err) => done({ ok: !e, said: `${out}${err}`.replace(/\s+/g, ' ').slice(0, 300) })));
const fine = async (p) => { const r = await p; expect(r.ok, r.said); return r; };

section('who reaches the code');
const info = await o.get(`${at}/git`);
await step('a developer joins, with the right to edit sites and to publish', async () => {
  const role = (await o.get('/roles')).find((r) => r.name === 'Site developer') ?? await o.post('/roles', { name: 'Site developer', permissions: ['site:edit', 'site:publish', 'media:read'] });
  if ((await o.get('/members')).some((m) => m.email === dev.email)) return 'there already';
  const { token } = await o.post('/invitations', { email: dev.email, roleIds: [role.id] }); await dev.api.post('/api/admin/invitations/accept', { token });
});
await step('they can clone within a minute of joining', () => until('the clone', async () => { const r = await git(dev, work, 'clone', '-q', info.httpUrl, 'dev'); if (!r.ok) throw new Error(r.said); return true; }, 60, 3000));
await step('an editor without site rights, an outsider and nobody may not', async () => {
  for (const who of [editor, outsider, { ...outsider, password: 'wrong', name: 'nobody' }]) { const r = await git(who, work, 'clone', '-q', info.httpUrl, `no-${who.name}`); expect(!r.ok, `${who.name} cloned it`); }
});

section('pushing');
const here = join(work, 'dev'), home = join(here, 'pages/home.html');
await step('a push reaches the console, and publishing makes it live', async () => {
  await writeFile(home, `<h1>The Bakery</h1><p>Pushed ${run}</p>`); await fine(git(dev, here, 'commit', '-qam', `Push ${run}`)); await fine(git(dev, here, 'push', '-q', 'origin', info.branch));
  await until('the console', async () => JSON.stringify(await d.get(`${at}/ide?branch=${info.branch}`)).includes(run) || (await d.get(`${at}/ide/files/pages/home.html?branch=${info.branch}`).catch(() => null))?.content?.includes(run), 30);
  const host = (await o.get('/domains')).find((x) => x.siteId === site.id).hostname; const out = await d.post(`${at}/publish?branch=${info.branch}`); expect(!out.conflict, out);
  await until('live', async () => (await (await fetch(`https://${host}/`)).text()).includes(`Pushed ${run}`), 120, 2000);
});
await step('the working branch cannot be deleted', async () => { expect(!(await git(dev, here, 'push', 'origin', `:${info.branch}`)).ok, 'it was deleted'); });
await step('a push to the live branch takes the right to publish', async () => {
  const live = info.releaseBranch ?? 'release', role = (await o.get('/roles')).find((r) => r.name === 'Site developer'), host = (await o.get('/domains')).find((x) => x.siteId === site.id).hostname;
  const may = (permissions) => o.put(`/roles/${role.id}`, { name: role.name, permissions });
  await writeFile(home, `<h1>The Bakery</h1><p>Straight ${run}</p>`); await fine(git(dev, here, 'commit', '-qam', 'Straight')); await fine(git(dev, here, 'push', '-q', 'origin', info.branch));
  await fine(git(dev, here, 'fetch', '-q')); await fine(git(dev, here, 'checkout', '-q', '-B', 'live', `origin/${live}`)); await fine(git(dev, here, 'merge', '-q', '--no-edit', '-X', 'theirs', info.branch));
  try {
    await may(['site:edit', 'media:read']);
    const refused = await git(dev, here, 'push', 'origin', `live:${live}`); expect(!refused.ok && /protected|not allowed/i.test(refused.said), `said: ${refused.said}`);
  } finally { await may(['site:edit', 'site:publish', 'media:read']); }
  await fine(git(dev, here, 'push', '-q', 'origin', `live:${live}`)); await fine(git(dev, here, 'checkout', '-q', info.branch));
  await until('live', async () => (await (await fetch(`https://${host}/`)).text()).includes(`Straight ${run}`), 120, 2000);
});
await step('the owner saves in the console meanwhile: the push is refused, and works after a pull', async () => {
  const b = info.branch; const { hashes = {} } = await o.get(`${at}/ide?branch=${b}`);
  await o.patch(`${at}/ide/files?branch=${b}`, { put: { 'pages/about.html': { content: `<h1>About us</h1><p>${run}</p>`, baseHash: hashes['pages/about.html'] ?? null } } }); await o.post(`${at}/git/commit`, { branch: b, targetBranch: null, newBranch: null, message: 'About' });
  await writeFile(home, `<h1>The Bakery</h1><p>Second ${run}</p>`); await fine(git(dev, here, 'commit', '-qam', 'Second')); expect(!(await git(dev, here, 'push', '-q', 'origin', b)).ok, 'the push overwrote it');
  await fine(git(dev, here, 'pull', '-q', '--rebase', 'origin', b)); await fine(git(dev, here, 'push', '-q', 'origin', b)); expect((await readFile(join(here, 'pages/about.html'), 'utf8')).includes(run), 'the owner\'s page is missing');
});
await step('an unsaved edit in the console is not lost to a push: the owner is asked', async () => {
  const b = info.branch; const { hashes = {} } = await o.get(`${at}/ide?branch=${b}`);
  await o.patch(`${at}/ide/files?branch=${b}`, { put: { 'pages/home.html': { content: `<h1>Owner ${run}</h1>`, baseHash: hashes['pages/home.html'] ?? null } } });
  await writeFile(home, `<h1>Dev ${run}</h1>`); await fine(git(dev, here, 'commit', '-qam', 'Third')); await fine(git(dev, here, 'push', '-q', 'origin', b));
  const mine = { branch: b, targetBranch: null, newBranch: null, message: 'Mine' }; equal(await o.status('POST', `${at}/git/commit`, mine), 409, 'committing over it');
  await o.post(`${at}/git/commit`, { ...mine, resolutions: { 'pages/home.html': `<h1>Both ${run}</h1>` } });
  await fine(git(dev, here, 'pull', '-q', 'origin', b)); expect((await readFile(home, 'utf8')).includes(`Both ${run}`), 'the answer is not in git');
});

section('leaving');
await step('a removed developer loses the code at once', async () => {
  const m = (await o.get('/members')).find((x) => x.email === dev.email); await o.del(`/members/${m.id ?? m.membershipId}`);
  const at0 = Date.now(); await until('refused', async () => !(await git(dev, here, 'fetch', '-q')).ok, 90, 2000); return `${Math.round((Date.now() - at0) / 1000)} s`;
});
await rm(work, { recursive: true, force: true });
await finish();
