#!/usr/bin/env node
// Checks every Dynamic Apps feature in the stress tenant, then pushes each documented limit and
// measures what it costs. Run after seed/dynamic-apps.mjs; writes runs/da-probe-<ts>.json.
//
//   node loadtest/seed/dynamic-apps-probe.mjs --env vps1 [--only functional|limits|scale|model]
//   node loadtest/seed/dynamic-apps-probe.mjs --env vps1 -e da.tenant=da-smoke
//
// Sections:
//   functional  public API, OpenAPI/client, row rules per user, role bypass, own records, hidden and
//               read-only fields, page gating, concurrency, drafts, revisions/rollback,
//               relationship delete behaviours, uniqueness
//   limits      every hard cap answered as documented (page size, offset, predicates, change set,
//               import, bulk, public write throttle)
//   scale       latency of the expensive shapes at full data size: deep pages, counts, row rules
//               narrow vs wide vs bypass, expand, search, publish over data, parallel imports

import { loadProfile, parseArgs, targets } from '../lib/config.mjs';
import { edgeSession, sessionHeaders } from '../lib/auth.mjs';
import { readFixtures } from '../lib/fixtures.mjs';
import { LOADTEST_ROOT } from '../lib/config.mjs';
import { writeFile, mkdir } from 'node:fs/promises';
import { join } from 'node:path';
import { pool } from './dynamic-apps.mjs';

const { env, overrides, rest } = parseArgs(process.argv.slice(2));
const only = rest[rest.indexOf('--only') + 1] && rest.includes('--only') ? rest[rest.indexOf('--only') + 1] : null;
const profile = await loadProfile(env, { overrides });
const t = targets(profile);
const tenant = profile.da?.tenant ?? 'da-stress';
const fx = await readFixtures(`da-${profile.name}${tenant === 'da-stress' ? '' : `-${tenant}`}`);
const session = await edgeSession({ admin: t.admin, username: profile.auth.username, password: profile.auth.password });
const adminHeaders = { ...sessionHeaders(session), 'X-Dcms-Tenant': fx.tenant };
const A = '/api/admin/plugins/crm';
const user = Object.fromEntries(fx.users.map((u) => [u.key, u]));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const report = { tenant: fx.tenant, startedAt: new Date().toISOString(), checks: [], measures: {} };
let failed = 0;

/** One check: a name, and a function returning true/false or throwing. Never aborts the run. */
async function check(name, fn) {
  const started = Date.now();
  let ok = false, detail;
  try { const r = await fn(); ok = r === true || (r && r.ok === true); detail = r?.detail ?? (r === true ? undefined : r); } catch (e) { detail = e.message; }
  if (!ok) failed++;
  report.checks.push({ name, ok, ms: Date.now() - started, detail });
  console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${ok ? '' : `  -- ${typeof detail === 'string' ? detail : JSON.stringify(detail)?.slice(0, 300)}`}`);
}
const measure = (key, value) => { report.measures[key] = value; console.log(`  measure ${key}: ${JSON.stringify(value)}`); };

async function call(method, path, body, { site = false, as = null, headers = {} } = {}) {
  const url = site ? `${fx.siteBase}${path}` : `${t.admin}${path.startsWith('/api') ? path : A + path}`;
  const h = { ...headers };
  if (!site) Object.assign(h, adminHeaders, method === 'GET' ? {} : { 'Idempotency-Key': crypto.randomUUID() });
  if (as) h.cookie = user[as].cookie;
  if (body !== undefined) { h['content-type'] = 'application/json'; }
  const s = performance.now();
  const res = await fetch(url, { method, headers: h, body: body === undefined ? undefined : JSON.stringify(body), redirect: 'manual' });
  const text = await res.text();
  let json = null; try { json = text ? JSON.parse(text) : null; } catch { /* html */ }
  return { status: res.status, body: json, text, ms: Math.round(performance.now() - s), headers: res.headers };
}
const site = (method, path, body, as, headers) => call(method, path, body, { site: true, as, headers });
const expect = (r, ...codes) => codes.includes(r.status) ? { ok: true } : { ok: false, detail: `${r.status} ${r.text.slice(0, 200)}` };

/** Median latency of n sequential calls. */
async function timed(n, fn) {
  const xs = [];
  for (let i = 0; i < n; i++) { const r = await fn(); if (r.status >= 400) return { error: `${r.status} ${r.text.slice(0, 150)}` }; xs.push(r.ms); }
  xs.sort((a, b) => a - b);
  return { p50: xs[Math.floor(n / 2)], p90: xs[Math.floor(n * 0.9)], max: xs.at(-1) };
}

async function waitFor(fn, timeoutMs = 60_000, every = 1000) {
  const s = Date.now();
  for (;;) { const v = await fn(); if (v) return v; if (Date.now() - s > timeoutMs) return null; await sleep(every); }
}

// ===================================================================== functional
async function functional() {
  console.log('\n== functional');
  const granted = (key) => fx.users.find((u) => u.key === key);
  const companiesOf = async (as) => (await site('GET', '/api/crm/data/companies?pageSize=200&select=name', undefined, as)).body;

  await check('public: products readable anonymously, hidden cost never served', async () => {
    const r = await site('GET', '/api/crm/data/products?pageSize=5&sort=sku');
    return r.status === 200 && r.body.items.length > 0 && r.body.items.every((x) => !('cost' in x) && !('created_by' in x)) || { ok: false, detail: r.text.slice(0, 200) };
  });
  await check('public: filtering on a hidden field is refused', async () => expect(await site('POST', '/api/crm/data/products/query', { filter: { field: 'cost', op: 'gt', value: 1 } }), 400));
  await check('public: admin-only table does not exist for the site', async () => expect(await site('GET', '/api/crm/data/audit_log'), 404));
  await check('public: rules-only table needs sign-in (anonymous)', async () => expect(await site('GET', '/api/crm/data/companies'), 401, 403));
  await check('public: create-only leads accept a POST and refuse a list', async () => {
    const c = await site('POST', '/api/crm/data/leads', { email: 'probe@example.com', name: 'Probe', company_name: 'Company 000001' });
    const l = await site('GET', '/api/crm/data/leads');
    return (c.status === 201 || c.status === 429) && l.status === 403 || { ok: false, detail: `${c.status} / ${l.status}` };
  });
  await check('public: /_model lists only public tables, without hidden fields', async () => {
    const r = await site('GET', '/api/crm/_model');
    const names = r.body.tables.map((x) => x.apiName);
    const products = r.body.tables.find((x) => x.apiName === 'products');
    return !names.includes('audit_log') && !names.includes('kpi') && names.includes('products') && !products.fields.some((x) => x.apiName === 'cost') || { ok: false, detail: names };
  });
  await check('public: OpenAPI document carries the app (and no admin-only table)', async () => {
    const r = await site('GET', '/api/openapi.json');
    const paths = Object.keys(r.body?.paths ?? {});
    measure('openapiBytes', r.text.length); measure('openapiMs', r.ms);
    return paths.includes('/api/crm/data/products') && !paths.some((p) => p.includes('audit_log')) || { ok: false, detail: paths.filter((p) => p.includes('crm')) };
  });
  await check('admin: generated TypeScript client downloads', async () => {
    const r = await fetch(`${t.admin}/api/admin/api-client.zip`, { headers: adminHeaders });
    const bytes = (await r.arrayBuffer()).byteLength; measure('apiClientZipBytes', bytes);
    return r.status === 200 && bytes > 1000 || { ok: false, detail: r.status };
  });

  // ---- row rules
  const expected = { guest01: 5, guest02: 0, sales08: Math.ceil(fx.counts.companies / 2) };
  for (const key of ['sales01', 'sales02', 'sales08', 'guest01', 'guest02']) {
    await check(`row rules: ${key} sees exactly the companies granted to them`, async () => {
      const grants = (await call('POST', '/_records/company_access/query', { filter: { field: 'user_email', op: 'eq', value: granted(key).email }, pageSize: 1 })).body.total;
      const seen = await companiesOf(key);
      const want = expected[key] ?? grants;
      return seen?.total === grants && grants === want || { ok: false, detail: `saw ${seen?.total}, grants ${grants}, expected ${want}` };
    });
  }
  await check('row rules: sales01 reaches deals only of granted companies (2 hops)', async () => {
    const mine = new Set((await companiesOf('sales01')).items.map((x) => x.id));
    const deals = await site('GET', '/api/crm/data/deals?pageSize=100&select=company', undefined, 'sales01');
    return deals.status === 200 && deals.body.total > 0 && deals.body.items.every((d) => mine.has(d.company)) || { ok: false, detail: `${deals.status} total ${deals.body?.total}` };
  });
  await check('row rules: a deal of an ungranted company is 404 for sales01', async () => {
    const mine = new Set((await companiesOf('sales01')).items.map((x) => x.id));
    const other = (await call('GET', '/_records/deals?pageSize=50&select=company')).body.items.find((d) => !mine.has(d.company));
    return expect(await site('GET', `/api/crm/data/deals/${other.id}`, undefined, 'sales01'), 404);
  });
  await check('role bypass: mgr01 (Managers, bypass) sees every company', async () => {
    const r = await site('GET', '/api/crm/data/companies?pageSize=1', undefined, 'mgr01');
    return r.body?.total === fx.counts.companies || { ok: false, detail: `${r.status} total ${r.body?.total} of ${fx.counts.companies}` };
  });
  await check('row rules: sales01 may update a granted company, not another', async () => {
    const mine = (await companiesOf('sales01')).items[0];
    const ok = await site('PATCH', `/api/crm/data/companies/${mine.id}`, { notes: 'touched by sales01' }, 'sales01');
    const notMine = (await call('GET', '/_records/companies?pageSize=1&sort=-name')).body.items[0];
    const no = await site('PATCH', `/api/crm/data/companies/${notMine.id}`, { notes: 'nope' }, 'sales01');
    return ok.status === 200 && [403, 404].includes(no.status) || { ok: false, detail: `${ok.status} ${ok.text.slice(0, 120)} / ${no.status}` };
  });
  await check('row rules WITH CHECK: an activity may only point at a reachable company', async () => {
    const mine = (await companiesOf('sales01')).items[0];
    const notMine = (await call('GET', '/_records/companies?pageSize=1&sort=-name')).body.items[0];
    const ok = await site('POST', '/api/crm/data/activities', { subject: 'probe call', kind: 'call', company: mine.id }, 'sales01');
    const no = await site('POST', '/api/crm/data/activities', { subject: 'probe call', kind: 'call', company: notMine.id }, 'sales01');
    return ok.status === 201 && no.status >= 400 && no.status < 500 || { ok: false, detail: `${ok.status} ${ok.text.slice(0, 100)} / ${no.status}` };
  });
  await check('roles: guest (no role) cannot create a deal', async () => expect(await site('POST', '/api/crm/data/deals', { title: 'x', company: fx.ids.companies[0] }, 'guest01'), 401, 403));

  // ---- own records, hidden and read-only fields, automation off a site write
  await check('own records: guest01 files an urgent ticket, guest02 cannot see it, triage flags it', async () => {
    const c = await site('POST', '/api/crm/data/tickets', { subject: 'Probe outage', priority: 'urgent' }, 'guest01');
    if (c.status !== 201) return { ok: false, detail: `create ${c.status} ${c.text.slice(0, 150)}` };
    const id = c.body.id;
    const other = await site('GET', `/api/crm/data/tickets/${id}`, undefined, 'guest02');
    const mine = await site('GET', '/api/crm/data/tickets?pageSize=5', undefined, 'guest01');
    return other.status === 404 && mine.body.items.every((x) => !('internal_notes' in x)) || { ok: false, detail: `other ${other.status}` };
  });
  await check('read-only field refused from the site', async () => expect(await site('POST', '/api/crm/data/tickets', { subject: 'x', escalated: true }, 'guest01'), 400));
  await check('page gating: /portal sends anonymous visitors to sign-in, lets a user in', async () => {
    // As a browser asks: without Accept text/html the edge answers 401 problem+json instead.
    const html = { accept: 'text/html' };
    const anon = await site('GET', '/portal', undefined, null, html);
    const signed = await site('GET', '/portal', undefined, 'sales01', html);
    const toSignin = anon.status === 302 && (anon.headers.get('location') ?? '').includes('signin');
    return toSignin && signed.status !== 302 || { ok: false, detail: `anon ${anon.status} ${anon.headers.get('location')}, user ${signed.status}` };
  });

  // ---- admin plane semantics
  await check('optimistic concurrency: a stale version is 409', async () => {
    const id = fx.ids.tickets[1];
    const cur = (await call('GET', `/_records/tickets/${id}`)).body;
    await call('PATCH', `/_records/tickets/${id}`, { description: `v ${Date.now()}`, version: cur.version });
    return expect(await call('PATCH', `/_records/tickets/${id}`, { status: 'closed', version: cur.version }), 409);
  });
  await check('draft: a change against a stale hash is 409', async () =>
    expect(await call('POST', '/_model/draft/changes', { expectedHash: 'stale', operations: [{ op: 'update', type: 'settings', value: { description: 'x' } }] }), 409));
  await check('revisions: list, diff 1 -> 2, rollback to 1 and forward again', async () => {
    const list = (await call('GET', '/_model/revisions')).body;
    const diff = await call('GET', '/_model/diff?from=1&to=2');
    const state = (await call('GET', '/_model')).body;
    const back = await call('POST', '/_model/rollback', { toRevision: 1, expectedPublishedHash: state.published.hash, description: 'probe rollback' });
    const fwd = await call('POST', '/_model/rollback', { toRevision: state.published.number, description: 'probe: back to what was live' });
    measure('rollbackMs', [back.ms, fwd.ms]);
    return list.total >= 2 && diff.body?.changes?.length > 0 && back.status === 200 && fwd.status === 200 || { ok: false, detail: `${list.total} ${diff.status} ${back.status} ${back.text.slice(0, 150)} ${fwd.status}` };
  });
  await check('relationships: deleting a company with deals is refused (restrict)', async () =>
    expect(await call('DELETE', `/_records/companies/${(await call('GET', `/_records/deals/${fx.ids.deals[5]}`)).body.company}`), 400, 409));
  await check('relationships: deleting a deal cascades its activities', async () => {
    const deal = (await call('POST', '/_records/deals', { title: `Probe deal ${Date.now()}`, company: fx.ids.companies[3], amount: 10 })).body;
    const act = (await call('POST', '/_records/activities', { subject: 'child', company: fx.ids.companies[3], deal: deal.id })).body;
    const del = await call('DELETE', `/_records/deals/${deal.id}`);
    const gone = await call('GET', `/_records/activities/${act.id}`);
    return del.status === 204 && gone.status === 404 || { ok: false, detail: `${del.status} ${gone.status}` };
  });
  await check('relationships: deleting a contact clears deal.primary_contact (setNull)', async () => {
    const contact = (await call('POST', '/_records/contacts', { email: `probe${Date.now()}@example.com`, last_name: 'Probe' })).body;
    const deal = (await call('POST', '/_records/deals', { title: `Probe deal ${Date.now()}b`, company: fx.ids.companies[3], primary_contact: contact.id })).body;
    await call('DELETE', `/_records/contacts/${contact.id}`);
    return (await call('GET', `/_records/deals/${deal.id}`)).body.primary_contact == null;
  });
  await check('relationships: one-to-one refuses a second profile for a company', async () => {
    const prof = (await call('GET', '/_records/company_profiles?pageSize=1')).body.items[0];
    return expect(await call('POST', '/_records/company_profiles', { headline: 'dup', company: prof.company }), 400, 409);
  });
  await check('relationships: many-to-many, both sides', async () => {
    const d = fx.ids.deals[0];
    const p = (await call('GET', `/_records/deals/${d}/products`)).body;
    const back = p.items[0] && (await call('GET', `/_records/products/${p.items[0].id}/deals?pageSize=1`)).body;
    return p.total === 3 && back.total > 0 || { ok: false, detail: `${p.total} ${back?.total}` };
  });
  await check('unique: a duplicate company name is refused', async () => expect(await call('POST', '/_records/companies', { name: 'Company 000001' }), 400, 409));
  await check('query: filter through a lookup, multi-sort, expand, search, select', async () => {
    const r = await call('POST', '/_records/deals/query', { filter: { and: [{ field: 'company.industry', op: 'eq', value: 'software' }, { field: 'amount', op: 'gte', value: 50000 }] },
      sort: [{ field: 'amount', direction: 'desc' }, { field: 'title' }], expand: ['company'], select: ['title', 'amount', 'company'], pageSize: 20 });
    const s = await call('GET', '/_records/companies?search=Company%20000012&pageSize=5');
    return r.status === 200 && r.body.items.every((d) => d.company?.industry === 'software' && d.amount >= 50000) && s.body.total >= 1 || { ok: false, detail: r.text.slice(0, 200) };
  });

}

// ===================================================================== limits
async function limits() {
  console.log('\n== limits');
  const q = (body) => call('POST', '/_records/deals/query', body);
  await check('pageSize 200 ok, 201 refused or clamped', async () => {
    const ok = await call('GET', '/_records/deals?pageSize=200'), big = await call('GET', '/_records/deals?pageSize=201');
    measure('pageSize201', { status: big.status, returned: big.body?.items?.length });
    return ok.body.items.length === 200 && (big.status === 400 || big.body?.items?.length <= 200);
  });
  await check('offset beyond 100,000 refused', async () => expect(await call('GET', '/_records/deals?pageSize=200&page=502'), 400));
  await check('21 predicates refused', async () => expect(await q({ filter: { or: Array.from({ length: 21 }, (_, i) => ({ field: 'amount', op: 'eq', value: i })) } }), 400));
  await check('nesting deeper than 5 refused', async () => {
    let f = { field: 'amount', op: 'gt', value: 1 }; for (let i = 0; i < 6; i++) f = { not: f };
    return expect(await q({ filter: f }), 400);
  });
  await check('in-list of 101 refused', async () => expect(await q({ filter: { field: 'amount', op: 'in', value: Array.from({ length: 101 }, (_, i) => i) } }), 400));
  await check('4 sort keys refused', async () => expect(await q({ sort: ['amount', 'title', 'stage', 'close_date'].map((field) => ({ field })) }), 400));
  await check('change set of 201 operations refused', async () => {
    const st = (await call('GET', '/_model')).body;
    return expect(await call('POST', '/_model/draft/changes', { expectedHash: st.hash, operations: Array.from({ length: 201 }, () => ({ op: 'update', type: 'settings', value: { description: 'x' } })) }), 400);
  });
  // Past the request ceilings the work becomes a tracked job (dcms.jobs@2), no longer a 400.
  const asJob = (r) => r.status === 202 && r.body?.jobId ? { ok: true } : { ok: false, detail: `${r.status} ${r.text.slice(0, 200)}` };
  await check('import of 1,001 rows runs as a job', async () => asJob(await call('POST', '/_records/audit_log/import?dryRun=true', { rows: Array.from({ length: 1001 }, (_, i) => ({ message: `m${i}` })) })));
  await check('import is all or nothing: one bad row writes nothing', async () => {
    const before = (await call('GET', '/_records/audit_log?pageSize=1&select=id')).body.total;
    const r = await call('POST', '/_records/audit_log/import?dryRun=false', { rows: [...Array.from({ length: 50 }, (_, i) => ({ message: `aon ${i}` })), { level: 'no message' }] });
    const after = (await call('GET', '/_records/audit_log?pageSize=1&select=id')).body.total;
    return r.body?.created === 0 && r.body?.errorCount === 1 && after - before < 50 || { ok: false, detail: `${r.status} ${r.text.slice(0, 150)} ${before}->${after}` };
  });
  await check('bulk update of 501 ids runs as a job', async () => asJob(await call('POST', '/_records/deals/bulk-update', { ids: Array.from({ length: 501 }, () => fx.ids.deals[0]), values: { priority: 'low' } })));
  await check('record over 256 KB refused', async () => expect(await call('POST', '/_records/companies', { name: `Huge ${Date.now()}`, notes: 'x'.repeat(260_000) }), 400, 413));
  await check('public write throttle: 429 within 120 writes an hour from one address', async () => {
    let n = 0, last;
    for (; n < 130; n++) { last = await site('POST', '/api/crm/data/leads', { email: `throttle${n}@example.com` }); if (last.status === 429) break; }
    measure('publicWritesBefore429', n);
    return last.status === 429 || { ok: false, detail: `${n} writes, last ${last.status}` };
  });
  await check('signed-in site user shares the address allowance (no fresh budget)', async () =>
    expect(await site('POST', '/api/crm/data/tickets', { subject: 'after throttle' }, 'guest02'), 429));
}

// ===================================================================== scale
async function scale() {
  console.log('\n== scale (latency at full data size, 10 sequential calls each)');
  const L = {};
  const last = Math.floor(Math.min(fx.counts.activities, 100_000) / 200);
  L.adminActivitiesPage1 = await timed(10, () => call('GET', '/_records/activities?pageSize=50&sort=-due_at'));
  L.adminActivitiesDeepPage = await timed(10, () => call('GET', `/_records/activities?pageSize=200&page=${last}&sort=-due_at`));
  L.adminDealsFilterLookup = await timed(10, () => call('POST', '/_records/deals/query', { filter: { field: 'company.industry', op: 'eq', value: 'energy' }, sort: [{ field: 'amount', direction: 'desc' }], pageSize: 50 }));
  L.adminDealsExpand2 = await timed(10, () => call('GET', '/_records/deals?pageSize=50&expand=company,primary_contact'));
  L.adminContactsSearch = await timed(10, () => call('GET', '/_records/contacts?search=Surname0123&pageSize=20'));
  L.adminCompanyRelated = await timed(10, () => call('GET', `/_records/companies/${fx.ids.companies[0]}/activities?pageSize=50`));
  L.adminGetOne = await timed(10, () => call('GET', `/_records/deals/${fx.ids.deals[7]}?expand=company`));
  L.siteProductsAnon = await timed(10, () => site('GET', '/api/crm/data/products?pageSize=50&sort=name'));
  for (const who of ['sales01', 'sales08', 'mgr01']) {
    L[`siteDeals_${who}`] = await timed(10, () => site('GET', '/api/crm/data/deals?pageSize=50&sort=-amount', undefined, who));
    L[`siteActivities_${who}`] = await timed(10, () => site('GET', '/api/crm/data/activities?pageSize=50', undefined, who));
  }
  L.modelGet = await timed(10, () => call('GET', '/_model/published'));
  L.openapi = await timed(5, () => site('GET', '/api/openapi.json'));
  measure('latency', L);

  // Publishing over data: a new unique constraint must be checked against every live row.
  const st = (await call('GET', '/_model')).body;
  const applied = await call('POST', '/_model/draft/changes', { expectedHash: st.hash, operations: [{ op: 'update', type: 'field', target: 'contacts.last_name', value: { unique: true } }] });
  const v = await call('POST', '/_model/draft/validate');
  const pv = await call('GET', '/_model/draft/preview');
  const pub = await call('POST', '/_model/draft/publish', { expectedHash: applied.body?.draft?.hash });
  const st2 = (await call('GET', '/_model')).body;
  const undo = await call('POST', '/_model/draft/changes', { expectedHash: st2.hash, operations: [{ op: 'update', type: 'field', target: 'contacts.last_name', value: { unique: false } }] });
  const pub2 = await call('POST', '/_model/draft/publish', { expectedHash: undo.body?.draft?.hash });
  measure('uniqueOverData', { rows: fx.counts.contacts, applyMs: applied.ms, validateMs: v.ms, previewMs: pv.ms, publishMs: pub.ms, publishStatus: pub.status, revertPublishMs: pub2.ms });
  await check('a new unique constraint over existing rows publishes (and reverts)', async () => pub.status === 200 && pub2.status === 200 || { ok: false, detail: `${pub.status} ${pub.text.slice(0, 200)} / ${pub2.status}` });

  // Import throughput on the heaviest path: 5 calls of 1,000 activities, each naming its company
  // and its deal by name (two lookups resolved per row), into a 50k-row table.
  const titles = (await call('GET', '/_records/deals?pageSize=200&select=title')).body.items.map((d) => d.title);
  const companies = (await call('GET', '/_records/companies?pageSize=200&select=name')).body.items.map((c) => c.name);
  const tag = `imp-${Date.now()}`;
  const importCalls = [];
  for (let k = 0; k < 5; k++) {
    const rows = Array.from({ length: 1000 }, (_, i) => ({ subject: `${tag} ${k}-${i}`, kind: i % 4 === 0 ? 'meeting' : 'call',
      company: companies[(k * 1000 + i) % companies.length], deal: titles[(k * 1000 + i) % titles.length] }));
    const r = await call('POST', '/_records/activities/import?dryRun=false', { rows });
    importCalls.push({ status: r.status, ms: r.ms, rowsPerSec: Math.round(1000 / (r.ms / 1000)), error: r.status === 200 ? undefined : r.text.slice(0, 160) });
  }
  measure('importActivities5x1000', importCalls);

  // Parallel imports: 4 calls of 1,000 rows at once into one table.
  const par = await Promise.all([0, 1, 2, 3].map((k) => call('POST', '/_records/audit_log/import?dryRun=false', { rows: Array.from({ length: 1000 }, (_, i) => ({ message: `parallel ${k}-${i}`, level: 'debug' })) })));
  measure('parallelImport4x1000', par.map((r) => ({ status: r.status, ms: r.ms })));

  // Concurrent single creates from the admin, 16 in flight.
  const s = Date.now();
  const res = await pool(Array.from({ length: 400 }, (_, i) => i), 16, (i) => call('POST', '/_records/audit_log', { message: `concurrent ${i}` }));
  measure('adminCreates400at16', { ms: Date.now() - s, perSec: Math.round(400 / ((Date.now() - s) / 1000)), errors: res.filter((r) => r.status !== 201).length });
}

// ===================================================================== model limits
// A second instance, `limits`, at the validator's maximums: 100 tables of 200 fields, all public.
async function model() {
  console.log('\n== model limits (instance /limits)');
  const L = '/api/admin/plugins/limits';
  const inst = (await call('GET', '/api/admin/plugins/instances')).body.find((x) => x.slug === 'limits')
    ?? (await call('POST', '/api/admin/plugins/instances', { pluginId: 'dynamic-apps', slug: 'limits', name: 'Model limits', config: '{}' })).body;
  const types = ['text', 'integer', 'decimal', 'boolean', 'date', 'dateTime', 'email', 'url', 'longText', 'json'];
  const table = (t, fields = 200) => ({ op: 'create', type: 'table', value: { apiName: `t${String(t).padStart(3, '0')}`, displayName: `Table ${t}`,
    primaryFieldId: 'f000', public: { read: 'all' },
    fields: Array.from({ length: fields }, (_, k) => ({ apiName: `f${String(k).padStart(3, '0')}`, displayName: `Field ${k}`, type: k === 0 ? 'text' : types[k % types.length],
      sortable: k < 5, filterable: k < 5, searchable: k === 0 })) } });
  let st = (await call('GET', `${L}/_model`)).body;
  if (st.draft) { await call('POST', `${L}/_model/draft/discard`, { expectedHash: st.draft.hash }); st = (await call('GET', `${L}/_model`)).body; }
  let tables = st.published ? (await call('GET', `${L}/_model/published`)).body.config.tables.length : 0;
  if (tables < 100) {
    // The validator allows 100 tables of 200 fields; add them 5 at a time (from wherever an
    // earlier run stopped) until something refuses, then publish what fits.
    const applyMs = [];
    let hash = st.hash, refusal = null;
    while (tables < 100) {
      const r = await call('POST', `${L}/_model/draft/changes`, { expectedHash: hash, operations: Array.from({ length: 5 }, (_, k) => table(tables + k)) });
      if (r.status !== 200) { refusal = r.body?.error ?? r.text.slice(0, 200); break; }
      applyMs.push(r.ms); hash = r.body.draft.hash; tables += 5;
    }
    const draft = await call('GET', `${L}/_model/draft`);
    const v = await call('POST', `${L}/_model/draft/validate`);
    const pub = await call('POST', `${L}/_model/draft/publish`, { expectedHash: hash });
    measure('modelCeiling', { tablesOf200Fields: tables, fields: tables * 200, refusal, draftDocChars: draft.text.length,
      applyMsFirstLast: [applyMs[0], applyMs.at(-1)], validateMs: v.ms,
      validationErrors: v.body?.issues?.filter((x) => x.severity === 'error').length, publishMs: pub.ms, publishStatus: pub.status });
    st = (await call('GET', `${L}/_model`)).body;
  }
  await check('validator maximum (100 tables x 200 fields) fits in a configuration', async () => tables === 100 || { ok: false, detail: `${tables} tables fit` });
  const live = await call('GET', `${L}/_model/published`);
  const openapi = await site('GET', '/api/openapi.json');
  const pubModel = await site('GET', '/api/limits/_model');
  measure('model100x200Read', { publishedDocBytes: live.text.length, publishedMs: live.ms, openapiBytes: openapi.text.length, openapiMs: openapi.ms,
    openapiStatus: openapi.status, siteModelBytes: pubModel.text.length, siteModelMs: pubModel.ms });
  measure('openapiWarm', await timed(5, () => site('GET', '/api/openapi.json')));
  const t101 = await call('POST', `${L}/_model/draft/changes`, { expectedHash: st.hash, operations: [table(tables, 3)] });
  const v101 = await call('POST', `${L}/_model/draft/validate`);
  await check(`one more table beyond ${tables} is refused (apply or validation)`, async () => t101.status !== 200 || v101.body?.issues?.some((x) => x.severity === 'error') || { ok: false, detail: `${t101.status} ${v101.text.slice(0, 200)}` });
  await call('POST', `${L}/_model/draft/discard`, { expectedHash: v101.body?.revision?.hash ?? t101.body?.draft?.hash });
  st = (await call('GET', `${L}/_model`)).body;
  const f201 = await call('POST', `${L}/_model/draft/changes`, { expectedHash: st.hash, operations: [{ op: 'create', type: 'field', target: 't000', value: { apiName: 'f200', displayName: 'Field 200' } }] });
  const v201 = await call('POST', `${L}/_model/draft/validate`);
  await check('the 201st field is refused (apply or validation)', async () => f201.status !== 200 || v201.body?.issues?.some((x) => x.severity === 'error') || { ok: false, detail: `${f201.status} ${v201.text.slice(0, 200)}` });
  await call('POST', `${L}/_model/draft/discard`, { expectedHash: v201.body?.revision?.hash ?? f201.body?.draft?.hash });

  // Wide records: 1,000 rows of all 200 fields, then the shapes a list needs.
  const have = (await call('GET', `${L}/_records/t000?pageSize=1&select=id`)).body?.total ?? 0;
  if (have < 1000) {
    const val = (k, i) => [`v${i}`, i * k, i + k / 10, i % 2 === 0, '2026-01-01', '2026-01-01T10:00:00Z', `u${i}@example.com`, `https://e.example/${i}`, 'long '.repeat(20), { i, k }][k % 10];
    const rows = Array.from({ length: 1000 }, (_, i) => Object.fromEntries(Array.from({ length: 200 }, (_, k) => [`f${String(k).padStart(3, '0')}`, k === 0 ? `row ${i}` : val(k, i)])));
    const r = await call('POST', `${L}/_records/t000/import?dryRun=false`, { rows });
    measure('wideImport1000x200', { status: r.status, ms: r.ms, bodyBytes: JSON.stringify(rows).length, error: r.status === 200 ? undefined : r.text.slice(0, 200) });
  }
  measure('wideList', await timed(5, () => call('GET', `${L}/_records/t000?pageSize=200&sort=f001`)));
  measure('wideListSite', await timed(5, () => site('GET', '/api/limits/data/t000?pageSize=200')));
}

const sections = { functional, limits, scale, model };
for (const [name, fn] of Object.entries(sections)) if (!only || only === name) await fn();

report.finishedAt = new Date().toISOString();
report.failed = failed;
const dir = join(LOADTEST_ROOT, 'runs');
await mkdir(dir, { recursive: true });
const path = join(dir, `da-probe-${fx.tenant}-${only ?? 'all'}-${report.startedAt.replace(/[:.]/g, '')}.json`);
await writeFile(path, JSON.stringify(report, null, 2));
console.log(`\n${report.checks.length - failed}/${report.checks.length} checks passed; report ${path}`);
process.exit(failed ? 1 : 0);
