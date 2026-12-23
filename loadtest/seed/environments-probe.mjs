#!/usr/bin/env node
// Environments, git configuration and solutions under concurrent work: correctness first, then time.
//
//   node loadtest/seed/environments-probe.mjs --env vps1 [--only commits|deploys|sites|limit|solutions|churn] [-e probe.workers=8]
//
// Needs provision.mjs's tenants. Each section makes its own items and checks an invariant that a
// race would break: every role made is committed once, production ends equal to development, no
// file of a site is lost, the environment limit holds, a package lands whole in every workspace,
// and a deleted environment never takes a repository others use. Exit 1 when any is broken.

import { loadProfile, parseArgs, targets } from '../lib/config.mjs';
import { edgeSession, sessionHeaders } from '../lib/auth.mjs';
import { AdminApi } from '../lib/api.mjs';
import { readFixtures } from '../lib/fixtures.mjs';

const { env, overrides, rest } = parseArgs(process.argv.slice(2));
const only = rest[rest.indexOf('--only') + 1] && rest.includes('--only') ? rest[rest.indexOf('--only') + 1].split(',') : null;
const profile = await loadProfile(env, { overrides });
const WORKERS = Number(profile.probe?.workers ?? 8);
const t = targets(profile);
const session = await edgeSession({ admin: t.admin, username: profile.auth.username, password: profile.auth.password });
const root = new AdminApi({ base: t.admin, session });
const tenants = (await readFixtures(profile.name)).tenants;
const run = Date.now().toString(36);

const times = {};
const checks = [];
const check = (name, ok, detail = '') => {
  checks.push({ name, ok });
  console.log(`${ok ? '  ok  ' : ' FAIL '} ${name}${detail === '' ? '' : `  [${detail}]`}`);
};
async function timed(key, act) {
  const at = performance.now();
  try { return await act(); } finally { (times[key] ??= []).push(performance.now() - at); }
}
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
/** act, answered or refused: what a race is judged by. */
const settle = async (act) => { try { return { ok: await act() }; } catch (e) { return { error: e }; } };

/** All of them, to their ends: a section that fails leaves nothing running into the next. */
const every = async (all) => {
  const failed = (await Promise.allSettled(all)).find((r) => r.status === 'rejected');
  if (failed) throw failed.reason;
};

/** One tenant's admin API in one environment. */
function at(tenant, environment) {
  const api = root.forTenant(tenant.slug);
  const headers = environment ? { 'X-Dcms-Environment': environment } : {};
  const call = (method, path, body) => api.request(method, `/api/admin${path}`, { body, headers });
  const job = async (key, method, path, body) => {
    const { jobId, ...answer } = await call(method, path, body) ?? {};
    if (!jobId) return answer;
    return await timed(key, async () => {
      for (const until = Date.now() + 600_000; ;) {
        const { job: j } = await call('GET', `/jobs/${jobId}`);
        if (['Succeeded', 'Failed', 'Canceled', 'Cancelled'].includes(j.status)) {
          if (j.status !== 'Succeeded') throw new Error(`${key}: ${j.status} ${j.error?.key ?? j.errorKey ?? j.error ?? ''} ${j.errorDetail ?? ''}`);
          return { ...answer, job: j };
        }
        if (Date.now() > until) throw new Error(`${key}: job ${jobId} still ${j.status} after 10 min`);
        await sleep(400);
      }
    });
  };
  return { call, job };
}

const list = async (tenant) => (await at(tenant).call('GET', '/environments')).environments;
const roles = async (tenant, environment) => (await at(tenant, environment).call('GET', '/roles')).map((r) => r.name);
async function ready(tenant, name) {
  for (const until = Date.now() + 300_000; Date.now() < until; await sleep(700)) {
    const e = (await list(tenant)).find((x) => x.name === name);
    if (e?.ready && e.headCommit) return e;
  }
  throw new Error(`${tenant.slug}/${name} never became ready`);
}
const role = (tenant, environment, name) => timed('role create', () => at(tenant, environment).call('POST', '/roles', { name, permissions: ['content:read'] }));
const uncommitted = async (tenant, environment) => (await at(tenant, environment).call('GET', '/environments/changes')).map((c) => c.id);

/** Commits everything waiting; "nothing to commit" is another worker having taken it. */
async function commit(tenant, environment, name, solution) {
  const done = await settle(() => at(tenant, environment).job('commit', 'POST', '/environments/migrations', { name, ...(solution ? { solution } : {}) }));
  if (done.error && !/nothing|noChanges|no changes/i.test(done.error.message)) throw done.error;
  return !done.error;
}
async function deploy(tenant, from, into, solution) {
  const q = `from=${from.id}${solution ? `&solution=${solution}` : ''}`;
  const pending = await timed('pending', () => at(tenant, into).call('GET', `/environments/pending?${q}`));
  if (!pending.length) return false;
  await at(tenant, into).job('deploy', 'POST', '/environments/pending/apply',
    { from: from.id, upTo: pending.at(-1).migration.migrationId, resolutions: {}, ...(solution ? { solution } : {}) });
  return true;
}

console.log(`environments probe: ${tenants.length} tenants, ${WORKERS} workers, run ${run}`);
await every(tenants.map(async (tenant) => {
  const have = await at(tenant).call('GET', '/environments');
  if (have.environments.length === 1) await at(tenant).call('POST', '/environments/enable', { name: `Line ${tenant.slug}` });
  // A run cut short may have left new items joining its solution.
  if (have.environments.length > 1) await at(tenant, 'development').call('PUT', '/solutions/preferred', { solution: null });
  if (!have.environments.some((e) => e.name === 'development')) {
    await timed('environment create', async () => { await at(tenant).call('POST', '/environments', { name: 'development' }); await ready(tenant, 'development'); });
  }
}));

const sections = {
  // Many people commit in one environment at once: each role is in exactly one commit, none is lost.
  async commits() {
    await every(tenants.map(async (tenant) => {
      const mine = Array.from({ length: WORKERS * 3 }, (_, i) => `lt-${run}-c${i}`);
      await Promise.all(Array.from({ length: WORKERS }, async (_, w) => {
        for (let i = w; i < mine.length; i += WORKERS) { await role(tenant, 'development', mine[i]); await commit(tenant, 'development', `w${w} ${mine[i]}`); }
      }));
      await commit(tenant, 'development', 'the rest');
      const left = (await uncommitted(tenant, 'development')).filter((id) => id.includes(`lt-${run}-c`));
      const items = (await at(tenant, 'development').call('GET', '/environments/migrations')).flatMap((m) => (m.changes ?? []).map((c) => c.id)).filter((id) => id.includes(`lt-${run}-c`));
      check(`${tenant.slug}: ${mine.length} roles by ${WORKERS} committers are all committed`, left.length === 0, left.length);
      check(`${tenant.slug}: each in exactly one commit`, items.length === mine.length && new Set(items).size === mine.length, `${items.length} of ${mine.length}`);
    }));
  },

  // Deploying while others commit: production ends equal to development.
  async deploys() {
    await every(tenants.map(async (tenant) => {
      const dev = (await list(tenant)).find((e) => e.name === 'development');
      let refused = 0;
      await Promise.all([
        (async () => { for (let i = 0; i < 8; i++) { await role(tenant, 'development', `lt-${run}-d${i}`); await commit(tenant, 'development', `d${i}`); } })(),
        ...[0, 1].map(async () => { for (let i = 0; i < 4; i++) { const r = await settle(() => deploy(tenant, dev, 'production')); if (r.error) { refused++; if (!/409|refused|Failed|changed|busy|stale|gone/i.test(r.error.message)) throw r.error; } await sleep(300); } }),
      ]);
      await deploy(tenant, dev, 'production');
      const [a, b] = await Promise.all([roles(tenant, 'development'), roles(tenant, 'production')]);
      const missing = a.filter((r) => r.startsWith(`lt-${run}-`) && !b.includes(r));
      check(`${tenant.slug}: production equals development after overlapping deployments`, missing.length === 0, `${missing.length} missing, ${refused} refused`);
    }));
  },

  // Several people commit to one site at once: no file is lost.
  async sites() {
    await every(tenants.map(async (tenant) => {
      const id = tenant.sitesByMode.StaticPrerender.siteId;
      const api = at(tenant);
      const { branch } = await api.call('GET', `/sites/${id}/git`);
      const b = encodeURIComponent(branch);
      await api.call('GET', `/sites/${id}/ide?branch=${b}`);      // a branch is opened before it is written
      let refused = 0;
      const wrote = [];
      await Promise.all(Array.from({ length: WORKERS }, async (_, w) => {
        for (let i = 0; i < 3; i++) {
          const path = `probe/${run}-${w}-${i}.txt`;
          await timed('site write', () => api.call('PATCH', `/sites/${id}/ide/files?branch=${b}`, { put: { [path]: { content: path, baseHash: null } } }));
          const r = await settle(() => timed('site commit', () => api.call('POST', `/sites/${id}/git/commit`, { branch, targetBranch: null, newBranch: null, message: path })));
          if (r.error) { if (r.error.status !== 409 && r.error.status !== 400) throw r.error; refused++; }
          wrote.push(path);
        }
      }));
      await settle(() => api.call('POST', `/sites/${id}/git/commit`, { branch, targetBranch: null, newBranch: null, message: 'the rest' }));
      const files = JSON.stringify(await api.call('GET', `/sites/${id}/ide?branch=${b}`));
      const lost = wrote.filter((p) => !files.includes(p));
      check(`${tenant.slug}: ${wrote.length} files by ${WORKERS} editors of one site all kept`, lost.length === 0, `${lost.length} lost, ${refused} commits refused`);
    }));
  },

  // Twelve environments asked for at once in a workspace that may have four.
  async limit() {
    const tenant = tenants[0];
    const path = `/tenants/${tenant.tenantId}/limits`;
    await root.request('PUT', `/api/admin${path}`, { body: { overrides: { 'workspace.environments': 4 } } });
    try {
      const answers = await Promise.all(Array.from({ length: 12 }, (_, i) => settle(() => at(tenant).call('POST', '/environments', { name: `lim${i}`, empty: true }))));
      const all = await list(tenant);
      check(`limit of 4 holds against 12 creates at once`, all.length <= 4, `${all.length} environments, ${answers.filter((a) => a.ok).length} accepted`);
      const bad = answers.filter((a) => a.error && a.error.status !== 409);
      check('the others are refused, not failed', bad.length === 0, bad[0]?.error.message.slice(0, 200) ?? '');
    } finally {
      await root.request('PUT', `/api/admin${path}`, { body: { overrides: {} } });
      for (const e of (await list(tenant)).filter((x) => x.name.startsWith('lim'))) { await settle(() => ready(tenant, e.name)); await at(tenant).call('DELETE', `/environments/${e.id}`); }
    }
  },

  // One package into every other workspace at once, then its upgrade.
  async solutions() {
    const [maker, ...takers] = tenants;
    const dev = (await list(maker)).find((e) => e.name === 'development');
    const name = `lt-${run}`;
    const made = await at(maker, 'development').job('solution create', 'POST', '/solutions', { uniqueName: name, displayName: name, description: null, publisherId: null });
    const id = made.id ?? made.job?.result?.id ?? (await at(maker, 'development').call('GET', '/solutions')).solutions.find((s) => s.uniqueName === name).id;
    await at(maker, 'development').call('PUT', '/solutions/preferred', { solution: id });
    const pack = async (version, from, count) => {
      for (let i = from; i < from + count; i++) await role(maker, 'development', `${name}-s${i}`);
      await commit(maker, 'development', version, id);
      await at(maker).job('version', 'POST', `/solutions/${id}/versions`, { version, notes: null, environment: dev.id });
      const res = await fetch(`${t.admin}/api/admin/solutions/${id}/versions/${version}/package`, { headers: { ...sessionHeaders(session), 'X-Dcms-Tenant': maker.slug } });
      if (!res.ok) throw new Error(`package ${version}: ${res.status}`);
      return new Blob([await res.arrayBuffer()], { type: 'application/zip' });
    };
    const importInto = async (tenant, zip) => {
      const form = new FormData(); form.append('file', zip, 'p.zip');
      const { uploadId } = await timed('upload', () => at(tenant).call('POST', '/solutions/uploads', form));
      const target = (await list(tenant)).find((e) => e.name === 'development').id;
      const plan = await timed('import plan', () => at(tenant).call('POST', '/solutions/import/plan', { source: { uploadId }, environment: target }));
      if (plan.blockers.length) throw new Error(`${tenant.slug}: ${JSON.stringify(plan.blockers)}`);
      await at(tenant).job('import', 'POST', '/solutions/import', { source: { uploadId }, environment: target, choices: { managed: true, variables: {}, linkReferences: {}, confirmRemovals: true } });
    };
    try {
      for (const [version, from, count] of [['1.0', 0, 20], ['1.1', 20, 20]]) {
        const zip = await pack(version, from, count);
        const failed = (await Promise.all(takers.map((x) => settle(() => importInto(x, zip))))).filter((r) => r.error);
        check(`${version} imports into ${takers.length} workspaces at once`, failed.length === 0, failed[0]?.error.message.slice(0, 240) ?? '');
        for (const x of takers) check(`${x.slug}: holds all ${from + count} roles`, (await roles(x, 'development')).filter((r) => r.startsWith(`${name}-s`)).length === from + count);
      }
      // The same upgrade asked for twice at once is done once.
      const again = await pack('1.2', 40, 5);
      const twice = await Promise.all([settle(() => importInto(takers[0], again)), settle(() => importInto(takers[0], again))]);
      const rolesNow = (await roles(takers[0], 'development')).filter((r) => r.startsWith(`${name}-s`)).length;
      check('one upgrade imported twice at once lands once, whole', twice.some((r) => r.ok !== undefined || !r.error) && rolesNow === 45, `${rolesNow} roles; ${twice.map((r) => r.error?.message.slice(0, 90) ?? 'ok').join(' | ')}`);
    } finally {
      await at(maker, 'development').call('PUT', '/solutions/preferred', { solution: null });
    }
  },

  // Environments made and deleted while a site is committed to: the shared repository stays.
  async churn() {
    await every(tenants.map(async (tenant) => {
      const id = tenant.sitesByMode.StaticPrerender.siteId;
      const before = await at(tenant).call('GET', `/sites/${id}/git`);
      for (let round = 0; round < 2; round++) {
        const names = [0, 1, 2].map((i) => `ch${round}${i}`);
        await Promise.all(names.map((name) => timed('environment create', async () => { await at(tenant).call('POST', '/environments', { name }); await ready(tenant, name); })));
        await role(tenant, names[0], `lt-${run}-x${round}`);
        const all = await list(tenant);
        await Promise.all(names.map((name) => timed('environment delete', () => at(tenant).call('DELETE', `/environments/${all.find((e) => e.name === name).id}`))));
      }
      const left = (await list(tenant)).filter((e) => e.name.startsWith('ch'));
      const after = await settle(() => at(tenant).call('GET', `/sites/${id}/ide?branch=${encodeURIComponent(before.branch)}`));
      check(`${tenant.slug}: 6 environments made and deleted, none left`, left.length === 0, left.map((e) => e.name).join());
      check(`${tenant.slug}: the site's repository outlives them`, !after.error && JSON.stringify(after.ok).includes('site.json'), after.error?.message.slice(0, 160) ?? '');
    }));
  },
};

for (const [name, act] of Object.entries(sections)) {
  if (only && !only.includes(name)) continue;
  const started = Date.now();
  console.log(`== ${name}`);
  const r = await settle(act);
  if (r.error) check(`${name} ran to its end`, false, r.error.message.slice(0, 400));
  console.log(`   ${((Date.now() - started) / 1000).toFixed(1)} s`);
}

console.log('\noperation                n      p50      p95      max (ms)');
for (const [key, all] of Object.entries(times)) {
  const s = all.sort((x, y) => x - y);
  const p = (q) => Math.round(s[Math.min(s.length - 1, Math.floor(q * s.length))]);
  console.log(`${key.padEnd(20)} ${String(s.length).padStart(5)} ${String(p(0.5)).padStart(8)} ${String(p(0.95)).padStart(8)} ${String(Math.round(s.at(-1))).padStart(8)}`);
}
const broken = checks.filter((c) => !c.ok);
console.log(`\n${checks.length - broken.length}/${checks.length} checks hold`);
process.exit(broken.length ? 1 : 0);
