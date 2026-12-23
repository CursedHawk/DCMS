// Two people change the same workspace at once, each on a branch with a preview of its own; the first
// lands, the second meets it, decides, and lands too. Then the previews are gone.
//   node loadtest/journeys/change.mjs      (after studio.mjs, which makes the workspace)
import { equal, expect, finish, inside, person, section, step, until } from './lib.mjs';

const slug = 'journey-studio', run = Date.now().toString(36), app = `faq-${run}`;
const [owner, dev] = [await person('owner'), await person('editor')];
const o = inside(owner, slug), oDev = inside(owner, slug, 'development'), d = inside(dev, slug, 'development');
const envs = async () => (await o.get('/environments')).environments, called = async (n) => (await envs()).find((e) => e.name === n);
const main = (await o.get('/solutions')).solutions.find((s) => s.uniqueName === 'main') ?? { id: (await called('production')).id };
const nameOf = async (who, slugged) => (await who.get('/plugins/instances')).find((i) => i.slug === slugged)?.name;

section('two changes at once');
await step('development has an app everybody shares', async () => { await d.post('/plugins/instances', { pluginId: 'forms', slug: app, name: 'Questions', config: '{}' }); await d.job('POST', '/environments/migrations', { name: `Questions ${run}` }); });
const start = async (who, name) => {
  const before = new Set((await envs()).map((e) => e.id)); await who.job('POST', `/solutions/${main.id}/changes`, { environment: (await called('development')).id, branch: `feature/${name}-${run}`, preview: true });
  return until('the preview', async () => (await envs()).find((e) => !before.has(e.id) && e.ready && JSON.stringify(e).includes(`${name}-${run}`)), 240, 2000);
};
const one = await step('the developer starts one, with a preview that has everything development has', async () => { const e = await start(d, 'one'); equal(await nameOf(inside(dev, slug, e.name), app), 'Questions'); return e; });
const two = await step('the owner starts another', () => start(oDev, 'two'));
const [p1, p2] = [inside(dev, slug, one?.name), inside(owner, slug, two?.name)];
await step('each renames the app in their own preview; nobody sees the other\'s', async () => {
  for (const [who, name] of [[p1, 'Ask us'], [p2, 'Help desk']]) { const i = (await who.get('/plugins/instances')).find((x) => x.slug === app); await who.put(`/plugins/instances/${i.id}`, { ...i, name }); await who.job('POST', '/environments/migrations', { name }); }
  equal([await nameOf(p1, app), await nameOf(p2, app), await nameOf(d, app)], ['Ask us', 'Help desk', 'Questions']);
});
const pending = (branch) => oDev.get(`/environments/pending?branch=${encodeURIComponent(branch)}`);
const land = async (branch, resolutions = {}) => oDev.job('POST', '/environments/pending/apply', { branch, upTo: (await pending(branch)).at(-1).migration.migrationId, resolutions });
await step('development takes from their branches', async () => { const e = await called('development'); await o.patch(`/environments/${e.id}`, { branchSources: 'feature/*' }); });
await step('the first lands in development', async () => { await land(`feature/one-${run}`); equal(await nameOf(d, app), 'Ask us'); });
await step('the second is a conflict, named, and does nothing until it is decided', async () => {
  const conflicts = (await pending(`feature/two-${run}`)).flatMap((p) => p.changes).filter((c) => c.outcome === 'conflict' || c.conflicts?.length); expect(conflicts.length, 'no conflict shown');
  let why; try { await land(`feature/two-${run}`); } catch (e) { why = e.message; } expect(why, 'it went through undecided'); equal(await nameOf(d, app), 'Ask us'); return why.slice(0, 120);
});
await step('decided, it lands', async () => {
  const p = (await pending(`feature/two-${run}`)).at(-1), c = p.changes.find((x) => x.id.includes(app));
  await land(`feature/two-${run}`, { [`${p.migration.migrationId}/${c.id}`]: 'overwrite' }); equal(await nameOf(d, app), 'Help desk');
});

section('afterwards');
await step('both previews are gone, and production heard nothing of it', async () => {
  await until('the previews are gone', async () => !(await envs()).some((e) => [one?.id, two?.id].includes(e.id)), 120, 3000); expect(!(await nameOf(o, app)), 'it is in production');
});
await finish();
