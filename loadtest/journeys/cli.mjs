// The command line as ordinary members use it: signing in through the browser, a developer who may not
// deploy to production, a solution packaged in one workspace and installed in another, and signing out.
//   node loadtest/journeys/cli.mjs      (after bakery.mjs and studio.mjs, which make the workspaces)
import { execFile, spawn } from 'node:child_process';
import { mkdtemp, rm, stat } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { ADMIN, AUTH, equal, expect, finish, inside, open, person, section, step, until } from './lib.mjs';

const run = Date.now().toString(36), work = await mkdtemp(join(tmpdir(), 'journey-cli-'));
const [owner, dev] = [await person('owner'), await person('editor')];
const env = (who) => ({ ...process.env, DCMS_CONFIG_DIR: join(work, who.name) });
const dcms = (who, ...args) => new Promise((done) => execFile('dcms', args, { env: env(who), cwd: work, timeout: 280_000, maxBuffer: 1 << 26 },
  (e, out, err) => done({ code: e ? e.code ?? 1 : 0, out, said: `${out}${err}`.replace(/\s+/g, ' ').trim().slice(0, 400) })));
const fine = async (p) => { const r = await p; expect(r.code === 0, r.said); return r; };
const refused = async (p, like) => { const r = await p; expect(r.code !== 0, `it went through: ${r.said}`); expect(like.test(r.said), `said: ${r.said}`); return r.said.slice(0, 140); };
const call = async (who, name, ...args) => JSON.parse((await fine(dcms(who, 'op', 'call', name, ...args))).out);

/** `dcms login`, approved (or not) in a browser where this person signs in. */
async function login(who, decision) {
  const cli = spawn('dcms', ['login', '--server', ADMIN], { env: { ...env(who), BROWSER: '/bin/true', DISPLAY: '' } });
  let said = ''; for (const s of [cli.stdout, cli.stderr]) s.on('data', (d) => { said += d; });
  const ended = new Promise((r) => cli.on('close', r));
  const code = await until('a code', async () => said.match(/user_code=([\w-]+)/)?.[1] ?? said.match(/\b[A-Z0-9]{4}-[A-Z0-9]{4}(?:-[A-Z0-9]{4})?\b/)?.[0], 30);
  const { page, context } = await open(null);
  await page.goto(`${AUTH}/connect/verify?user_code=${encodeURIComponent(code)}`);
  if (await page.locator('input[type=password]').count()) { await page.fill('input[type=email]', who.email); await page.fill('input[type=password]', who.password); await page.locator('button[type=submit]').first().click(); await page.waitForURL(/connect\/verify/); }
  expect((await page.innerText('body')).includes(who.email), 'the page does not say who signs in');
  await page.locator(`button[value=${decision}]`).click(); await page.waitForURL(decision === 'approve' ? /done=1/ : /denied=1/); await context.close();
  const status = await Promise.race([ended, new Promise((r) => setTimeout(() => { cli.kill(); r('still waiting'); }, 40_000))]);
  return { status, said: said.replace(/\s+/g, ' ').slice(-200) };
}

section('signing in');
await step('nothing works before signing in, and it says how', async () => refused(dcms(dev, 'config', 'status', '-w', 'journey-studio'), /dcms login/));
await step('denied in the browser, the command line is not signed in', async () => { const r = await login(dev, 'deny'); expect(r.status !== 0 && r.status !== 'still waiting', r); await refused(dcms(dev, 'config', 'status', '-w', 'journey-studio'), /dcms login/); return r.said; });
for (const who of [dev, owner]) await step(`${who.name} approves in the browser and is signed in`, async () => { const r = await login(who, 'approve'); equal(r.status, 0, r.said); });
await step('the sign-in on disk is nobody else\'s to read', async () => { const { readdir } = await import('node:fs/promises'); for (const f of await readdir(join(work, dev.name))) equal((await stat(join(work, dev.name, f))).mode & 0o077, 0, f); });

section('what a developer may do from it');
const S = ['-w', 'journey-studio'], D = [...S, '--env', 'development'], app = `tips-${run}`;
await step('only their own workspaces are listed', async () => { const { workspaces } = await call(dev, 'account.summary', ...S); const slugs = workspaces.map((w) => w.slug); expect(slugs.includes('journey-studio') && !slugs.includes('test1'), slugs); });
await step('another company\'s workspace is refused', async () => refused(dcms(dev, 'config', 'status', '-w', 'test1'), /not found|forbidden|may not|permission|403|404/i));
await step('an app is added in development and committed', async () => {
  await call(dev, 'plugins.install', ...D, '-b', JSON.stringify({ pluginId: 'blog', slug: app, name: `Tips ${run}`, config: '{}' }));
  const st = await fine(dcms(dev, 'config', 'status', ...D)); expect(st.said.includes(app), st.said); await fine(dcms(dev, 'config', 'commit', '-m', `Tips ${run}`, ...D));
});
await step('deploying it to production is refused, with the reason', async () => refused(dcms(dev, 'config', 'deploy', '--from', 'development', ...S, '--env', 'production'), /permission|promote|not allowed|forbidden|may not/i));
await step('a person\'s work, like inviting, is not for a command line', async () => refused(dcms(dev, 'op', 'call', 'people.invite', ...S, '-b', '{"email":"x@dcms.test","roleIds":[]}'), /./));

section('a solution, from one company to another');
const o = inside(owner, 'journey-studio'), solution = `kit${run}`, pkg = join(work, 'kit.zip');
await step('the owner exports one app of development as a solution, version 1.0.0', async () => {
  const devEnv = (await o.get('/environments')).environments.find((e) => e.name === 'development');
  await o.job('POST', '/solutions/export-environment', { uniqueName: solution, displayName: `Kit ${run}`, publisherId: null, environment: devEnv.id, items: [`plugins/${app}`], version: '1.0.0', notes: null });
  await fine(dcms(owner, 'solution', 'export', solution, '1.0.0', '-o', pkg, ...D)); expect((await stat(pkg)).size > 300, 'an empty package');
});
await step('the developer may not import into the other company', async () => refused(dcms(dev, 'solution', 'import', pkg, '--yes', '-w', 'journey-bakery'), /./));
await step('its owner sees the plan first, then imports it', async () => {
  const B = ['-w', 'journey-bakery']; const plan = await fine(dcms(owner, 'solution', 'import', pkg, ...B)); expect(plan.said.includes(app), plan.said);
  const b = inside(owner, 'journey-bakery'); expect(!(await b.get('/plugins/instances')).some((i) => i.slug === app), 'the plan imported it');
  await fine(dcms(owner, 'solution', 'import', pkg, '--yes', ...B)); expect((await b.get('/plugins/instances')).some((i) => i.slug === app && i.enabled), 'the app is not there');
});
await step('version 1.1.0 with a second app upgrades it there', async () => {
  const more = `more-${run}`; await fine(dcms(owner, 'op', 'call', 'plugins.install', ...D, '-b', JSON.stringify({ pluginId: 'forms', slug: more, name: `More ${run}`, config: '{}' })));
  const s = (await o.get('/solutions')).solutions.find((x) => x.uniqueName === solution); await inside(owner, 'journey-studio', 'development').job('POST', `/solutions/${s.id}/items`, { kind: null, key: null, items: [`plugins/${more}`] });
  await fine(dcms(owner, 'config', 'commit', '-m', 'More', '--solution', solution, ...D)).catch((e) => { if (!/nothing/i.test(e.message)) throw e; }); await fine(dcms(owner, 'solution', 'version', solution, '1.1.0', ...D));
  await fine(dcms(owner, 'solution', 'export', solution, '1.1.0', '-o', pkg, ...D)); await fine(dcms(owner, 'solution', 'import', pkg, '--yes', '-w', 'journey-bakery'));
  const there = (await inside(owner, 'journey-bakery').get('/plugins/instances')).map((i) => i.slug); expect([app, more].every((x) => there.includes(x)), there);
});
await step('uninstalled, its apps are off and their data is kept', async () => {
  await fine(dcms(owner, 'solution', 'uninstall', solution, '--yes', '-w', 'journey-bakery'));
  const left = (await inside(owner, 'journey-bakery').get('/plugins/instances')).filter((i) => i.slug === app); expect(left.every((i) => !i.enabled), left);
});

section('signing out');
await step('the account page lists this command line, and revoking it there ends it', async () => {
  const devices = await dev.api.get('/account/api/devices').catch((e) => e.message); expect(Array.isArray(devices) && devices.length, devices);
  for (const d of devices) await dev.api.request('DELETE', `/account/api/devices/${d.id}`);
  return until('refused', async () => { const r = await dcms(dev, 'config', 'status', ...D); return r.code !== 0 && r.said.slice(0, 120); }, 660, 15000); // its access token lives ten minutes
});
await step('dcms logout forgets the sign-in', async () => { await fine(dcms(owner, 'logout')); return refused(dcms(owner, 'config', 'status', ...D), /dcms login/); });
await rm(work, { recursive: true, force: true });
await finish();
