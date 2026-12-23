// A team that ships through a pipeline: a developer, a reviewer and an owner, each with their own
// role, development into production, and nothing live without a second person's approval.
//   node loadtest/journeys/studio.mjs
import { equal, expect, finish, harness, inside, open, person, section, shot, step, until } from './lib.mjs';

const slug = 'journey-studio', run = Date.now().toString(36);
const [owner, dev, reviewer] = [await person('owner'), await person('editor'), await person('reviewer')];
const o = inside(owner, slug), oDev = inside(owner, slug, 'development');
const d = inside(dev, slug, 'development'), dProd = inside(dev, slug, 'production');
const r = inside(reviewer, slug, 'production');

section('the team and its pipeline');
await step('an operator opens the workspace, the owner accepts', async () => {
  if (await o.status('GET', '/members') === 200) return 'there already';
  const { invitationLink } = await (await harness()).post('/api/admin/platform/tenants', { slug, name: 'Studio', ownerEmail: owner.email });
  const token = new URL(invitationLink).searchParams.get('token') ?? invitationLink.split('/').pop();
  await owner.api.post('/api/admin/invitations/accept', { token });
});
await step('a Developer and a Reviewer join, each with their own rights', async () => {
  const roles = await o.get('/roles');
  for (const [name, who, permissions] of [
    ['Developer', dev, ['content:read', 'content:write', 'plugins:manage', 'environments:commit', 'environments:manage']],
    ['Reviewer', reviewer, ['content:read', 'environments:promote']],
  ]) {
    const role = roles.find((x) => x.name === name) ?? await o.post('/roles', { name, permissions });
    if ((await o.get('/members')).some((m) => m.email === who.email)) continue;
    const { token } = await o.post('/invitations', { email: who.email, roleIds: [role.id] });
    await who.api.post('/api/admin/invitations/accept', { token });
  }
});
const list = async () => (await o.get('/environments')).environments;
const envs = await step('the owner turns environments on, with development before production', async () => {
  if (!(await o.get('/environments')).enabled) await o.job('POST', '/environments/enable', { name: 'Web' });
  if (!(await list()).some((e) => e.name === 'development')) await o.post('/environments', { name: 'development' });
  await until('development is ready', async () => (await list()).find((e) => e.name === 'development' && e.ready && e.headCommit), 240, 1500);
  const all = await list(); const [development, production] = ['development', 'production'].map((n) => all.find((e) => e.name === n));
  await o.patch(`/environments/${production.id}`, { promotesFrom: [development.id], requiredApprovals: 1 });
  equal((await list()).find((e) => e.name === 'production').requiredApprovals, 1); return { development, production };
});
if (!envs) await finish();

section('a change, from development to production');
const app = `news-${run}`;
await step('the developer adds an app in development and commits it', async () => {
  await d.post('/plugins/instances', { pluginId: 'blog', slug: app, name: `News ${run}`, config: '{}' });
  const changes = await d.get('/environments/changes'); expect(changes.some((c) => JSON.stringify(c).includes(app)), changes.map((c) => c.id));
  await d.job('POST', '/environments/migrations', { name: `News ${run}` });
});
await step('production has not changed', async () => expect(!(await o.get('/plugins/instances')).some((i) => i.slug === app), 'it is live already'));
const upTo = async () => (await o.get(`/environments/pending?from=${envs.development.id}`)).at(-1)?.migration.migrationId;
const deployBy = async (who) => who.job('POST', '/environments/pending/apply', { from: envs.development.id, upTo: await upTo(), resolutions: {} });
const refused = async (act) => { try { await act(); } catch (e) { return e.message; } throw new Error('it went through'); };
await step('the developer may not deploy it', async () => { const why = await refused(() => deployBy(dProd)); expect(/403/.test(why), why); });
await step('without an approval even the owner may not', async () => { const why = await refused(() => deployBy(o)); expect(/needsApproval/.test(why), why); return why.slice(0, 90); });
const request = await step('the developer opens a deploy request', () => dProd.post('/environments/deploy-requests', { from: envs.development.id, branch: null, title: `News ${run}` }));
await step('the developer may not approve it', async () => equal(await dProd.status('POST', `/environments/deploy-requests/${request.number}/approve`), 403));
await step('the reviewer sees it, 0 of 1, and approves', async () => {
  const mine = (await r.get('/environments/deploy-requests')).find((x) => x.number === request.number); equal([mine.approvals, mine.required], [0, 1]);
  equal((await r.post(`/environments/deploy-requests/${request.number}/approve`)).approvals, 1);
});
await step('their own approval does not let the reviewer deploy it', async () => { const why = await refused(() => deployBy(r)); expect(/needsApproval/.test(why), why); });
await step('a later commit needs approving again', async () => {
  await d.post('/plugins/instances', { pluginId: 'blog', slug: `more-${run}`, name: `More ${run}`, config: '{}' }); await d.job('POST', '/environments/migrations', { name: `More ${run}` });
  const why = await refused(() => deployBy(o)); expect(/needsApproval/.test(why), why);
  await until('the request shows the new commit', async () => (await r.get('/environments/deploy-requests')).find((x) => x.number === request.number)?.approvals === 0, 30);
  await r.post(`/environments/deploy-requests/${request.number}/approve`);
});
await step('approved, the owner deploys: production has both apps', async () => {
  await deployBy(o); const have = (await o.get('/plugins/instances')).map((i) => i.slug); expect(have.includes(app) && have.includes(`more-${run}`), have);
});
await step('the request is closed and nothing is left to deploy', async () => {
  await until('closed', async () => !(await r.get('/environments/deploy-requests')).some((x) => x.number === request.number), 30); equal((await o.get(`/environments/pending?from=${envs.development.id}`)).length, 0);
});
await step('the owner takes the last commit back: off in production, still on in development, and it needs approving again', async () => {
  const last = (await o.get('/environments/migrations'))[0]; expect(last.name === `More ${run}`, last.name);
  await o.job('POST', `/environments/migrations/${last.migrationId}/rollback`, { resolutions: {} });
  const on = (await o.get('/plugins/instances')).filter((i) => i.slug.endsWith(run) && i.enabled).map((i) => i.slug); equal(on, [app], 'production');
  expect((await oDev.get('/plugins/instances')).some((i) => i.slug === `more-${run}` && i.enabled), 'development lost it');
  const why = await refused(() => deployBy(o)); expect(/needsApproval/.test(why), why);
});

section('in the browser');
await step('the reviewer reads the deploy page without errors', async () => {
  const b = await open(reviewer); await b.page.evaluate((s) => { localStorage.setItem('dcms.tenant', s); sessionStorage.setItem('dcms.tenant', s); }, slug);
  await b.page.goto(`${process.env.ADMIN ?? 'https://admin.highgeek.eu'}/solutions`); await b.page.waitForTimeout(4000); await shot(b.page, 'studio-reviewer-solutions');
  const met = b.trouble.filter((t) => !/1006/.test(t)); await b.context.close(); equal(met, []);
});
await step('two tabs, two environments, neither moves the other', async () => {
  const b = await open(owner); const base = process.env.ADMIN ?? 'https://admin.highgeek.eu';
  await b.page.evaluate((s) => { localStorage.setItem('dcms.tenant', s); sessionStorage.setItem('dcms.tenant', s); }, slug);
  const second = await b.context.newPage(); const seen = { one: new Set(), two: new Set() };
  for (const [page, key] of [[b.page, 'one'], [second, 'two']]) page.on('request', (q) => { if (/\/api\/admin\/plugins\/instances/.test(q.url())) seen[key].add(q.headers()['x-dcms-environment'] ?? 'production'); });
  await second.goto(base); await second.evaluate(([s]) => { sessionStorage.setItem('dcms.tenant', s); sessionStorage.setItem(`dcms.environment:${s}`, 'development'); localStorage.setItem(`dcms.environment:${s}`, 'development'); }, [slug]);
  await b.page.evaluate(([s]) => sessionStorage.setItem(`dcms.environment:${s}`, 'production'), [slug]);
  for (const page of [second, b.page]) { await page.goto(`${base}/content`); await page.waitForTimeout(3500); }
  await shot(b.page, 'studio-tab-production'); await shot(second, 'studio-tab-development'); await b.context.close();
  equal({ one: [...seen.one], two: [...seen.two] }, { one: ['production'], two: ['development'] });
});
await finish();
