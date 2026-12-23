// What the journeys share: people who register and sign in like anyone else, their admin API, a
// browser each, and a reporter that carries on after a failure and says what the server said.
//
// The only super admin here is the harness account, and only to open a workspace: everything a
// journey does, an ordinary member does, so permissions and approvals are met rather than skipped.

import { randomBytes } from 'node:crypto';
import { existsSync } from 'node:fs';
import { mkdir, readFile, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { chromium } from '@playwright/test';
import { edgeSession } from '../lib/auth.mjs';
import { AdminApi, HttpError } from '../lib/api.mjs';
import { LOADTEST_ROOT, loadProfile, targets } from '../lib/config.mjs';

export const profile = await loadProfile(process.env.JOURNEY_ENV ?? 'vps1', { overrides: {} });
export const { admin: ADMIN } = targets(profile);
export const AUTH = ADMIN.replace('://admin.', '://auth.');
export const SHOTS = join(LOADTEST_ROOT, 'runs', 'journeys');
await mkdir(SHOTS, { recursive: true });
const CAST = join(LOADTEST_ROOT, 'fixtures', 'journey-cast.json');
export const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const cast = existsSync(CAST) ? JSON.parse(await readFile(CAST, 'utf8')) : {};

/** A person by a short name: registered through the sign-up form the first time, kept after. */
export async function person(name) {
  if (!cast[name]) {
    const email = `test+j-${name}@highgeek.eu`, password = `Jr1!${randomBytes(18).toString('base64url')}`;
    const page = await fetch(`${AUTH}/account/register`);
    const token = (await page.text()).match(/name="__RequestVerificationToken"[^>]*value="([^"]+)"/)[1];
    const res = await fetch(`${AUTH}/account/register`, {
      method: 'POST', redirect: 'manual',
      headers: { cookie: page.headers.getSetCookie().map((c) => c.split(';')[0]).join('; '), origin: AUTH, 'content-type': 'application/x-www-form-urlencoded' },
      body: new URLSearchParams({ __RequestVerificationToken: token, email, password, confirmPassword: password }),
    });
    if (res.status !== 302) throw new Error(`register ${email}: ${res.status} ${(await res.text()).match(/class="error"[^>]*>([^<]+)/)?.[1] ?? ''}`);
    cast[name] = { email, password };
    await writeFile(CAST, JSON.stringify(cast, null, 2), { mode: 0o600 });
  }
  const { email, password } = cast[name];
  const session = await signedIn(name, email, password);
  return { name, email, password, session, api: new AdminApi({ base: ADMIN, session }) };
}

/**
 * Signed in once and kept, as a browser keeps it: the sign-in host takes 30 requests a minute from one
 * address, and a cast signing in on every run would spend its time waiting.
 */
async function signedIn(name, username, password) {
  const kept = cast[name]?.session;
  if (kept && (await fetch(`${ADMIN}/.edge/me`, { headers: { cookie: kept.cookie } })).status === 200) return kept;
  const session = await edgeSession({ admin: ADMIN, username, password });
  cast[name] = { ...cast[name], session };
  await writeFile(CAST, JSON.stringify(cast, null, 2), { mode: 0o600 });
  return session;
}

export const harness = async () => new AdminApi({
  base: ADMIN, session: await signedIn('(harness)', profile.auth.username, profile.auth.password),
});

/** An API scoped to a workspace and, when named, an environment. */
export function inside(who, slug, environment) {
  const api = who.api.forTenant(slug);
  const headers = environment ? { 'X-Dcms-Environment': environment } : {};
  const send = (method, path, body, options = {}) => api.request(method, `/api/admin${path}`, { body, headers, ...options });
  return {
    get: (p) => send('GET', p), post: (p, b = {}) => send('POST', p, b), put: (p, b) => send('PUT', p, b),
    patch: (p, b) => send('PATCH', p, b), del: (p) => send('DELETE', p),
    /** The status a call answers with, refused or not. */
    status: async (method, p, b) => { try { await send(method, p, b, { raw: true }); return 200; } catch (e) { if (e instanceof HttpError) return e.status; throw e; } },
    /** A call that queues a job, once the job is done. */
    async job(method, p, b, minutes = 5) {
      const { jobId, ...answer } = (await send(method, p, b)) ?? {};
      if (!jobId) return answer;
      for (const until = Date.now() + minutes * 60_000; ;) {
        const { job } = await send('GET', `/jobs/${jobId}`);
        if (job.status === 'Succeeded') return { ...answer, ...job.result };
        if (job.status === 'Failed' || job.status === 'Canceled') throw new Error(`${job.kind} ${job.status}: ${job.errorKey} ${job.errorDetail ?? ''}`);
        if (Date.now() > until) throw new Error(`${job.kind} still ${job.status}`);
        await sleep(700);
      }
    },
  };
}

/** Until it answers something truthy. */
export async function until(what, act, seconds = 30, every = 700) {
  let last;
  for (const end = Date.now() + seconds * 1000; Date.now() < end; await sleep(every)) {
    try { const v = await act(); if (v) return v; last = v; } catch (e) { last = e.message; }
  }
  throw new Error(`${what}: not within ${seconds} s (${JSON.stringify(last)?.slice(0, 200)})`);
}

const results = [];
export const results_ = results;
let area = '';
export const section = (name) => { area = name; console.log(`\n== ${name}`); };
/** One thing a person does or sees. A failure is written down and the journey goes on. */
export async function step(name, act) {
  const at = Date.now();
  try {
    const said = await act();
    results.push({ area, name, ok: true, ms: Date.now() - at });
    console.log(`  ok   ${name}${typeof said === 'string' ? `: ${said}` : ''}`);
    return said;
  } catch (e) {
    results.push({ area, name, ok: false, ms: Date.now() - at, error: e.message });
    console.log(` FAIL  ${name}: ${e.message.replace(/\s+/g, ' ').slice(0, 420)}`);
    return undefined;
  }
}
export const expect = (ok, why) => { if (!ok) throw new Error(typeof why === 'string' ? why : JSON.stringify(why)); };
export const equal = (got, want, why = '') => expect(JSON.stringify(got) === JSON.stringify(want), `${why} got ${JSON.stringify(got)}, wanted ${JSON.stringify(want)}`);

let browser;
/** A browser of their own, signed in to the console, that writes down every error it meets. */
export async function open(who, { width = 1280, height = 900 } = {}) {
  browser ??= await chromium.launch();
  const context = await browser.newContext({ viewport: { width, height }, locale: 'en-US' });
  const page = await context.newPage();
  page.setDefaultTimeout(15_000);
  const trouble = [];
  page.on('pageerror', (e) => trouble.push(`script: ${e.message.slice(0, 200)}`));
  page.on('response', (r) => { if (r.status() >= 500) trouble.push(`${r.status()} ${r.request().method()} ${r.url().replace(/^https:\/\/[^/]+/, '')}`); });
  page.on('console', (m) => { if (m.type() === 'error' && !/Failed to load resource/.test(m.text())) trouble.push(`console: ${m.text().slice(0, 200)}`); });
  if (who) {
    await context.addCookies(who.session.cookie.split(/;\s*/).map((c) => ({
      name: c.slice(0, c.indexOf('=')), value: c.slice(c.indexOf('=') + 1), domain: new URL(ADMIN).host, path: '/', secure: true, httpOnly: true, sameSite: 'Lax',
    })));
    await page.goto(ADMIN); await page.waitForTimeout(2500);
    await page.evaluate(() => localStorage.setItem('dcms.storage-notice', '1')).catch(() => {});
  }
  return { page, context, trouble };
}
export const shot = (page, name) => page.screenshot({ path: join(SHOTS, `${name}.png`) });

/** The editor back in the bakery's team: its own story ends with them leaving it. */
export async function rejoin(o, editor) {
  if ((await o.get('/members')).some((m) => m.email === editor.email)) return;
  const role = (await o.get('/roles')).find((r) => r.name === 'Editor');
  await editor.api.post('/api/admin/invitations/accept', { token: (await o.post('/invitations', { email: editor.email, roleIds: [role.id] })).token });
}

export async function finish() {
  await browser?.close();
  const failed = results.filter((r) => !r.ok);
  console.log(`\n${results.length - failed.length}/${results.length} steps fine`);
  for (const f of failed) console.log(` - [${f.area}] ${f.name}: ${f.error.replace(/\s+/g, ' ').slice(0, 300)}`);
  process.exit(failed.length ? 1 : 0);
}
