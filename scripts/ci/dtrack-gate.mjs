// Dependency gate: waits until Dependency-Track has processed the BOM this job uploaded (and run
// vulnerability analysis and policy evaluation on it), then prints the project's open policy
// violations and exits 1 if any is FAIL. The sbom job is allow_failure, so a FAIL turns it
// orange; it never blocks a deploy.
//   node scripts/ci/dtrack-gate.mjs <upload-response.json>
// Env: DTRACK_API_URL, DTRACK_API_KEY (team needs VIEW_PORTFOLIO + VIEW_POLICY_VIOLATION),
//      CI_PROJECT_NAME, CI_COMMIT_REF_NAME.
import { readFileSync } from 'node:fs';

const { DTRACK_API_URL: base, DTRACK_API_KEY: key, CI_PROJECT_NAME: name, CI_COMMIT_REF_NAME: version } = process.env;
const { token } = JSON.parse(readFileSync(process.argv[2], 'utf8'));
const PAGE = 500;
const MAX_ROWS = 40; // per state; the full list is one click away in the UI

async function get(path) {
  const res = await fetch(base + path, { headers: { 'X-Api-Key': key, Accept: 'application/json' } });
  if (!res.ok) throw new Error(`GET ${path} -> ${res.status} ${await res.text()}`);
  return res.json();
}
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const deadline = Date.now() + 10 * 60_000;
while ((await get(`/api/v1/event/token/${token}`)).processing) {
  if (Date.now() > deadline) throw new Error('Dependency-Track still processing after 10 min');
  await sleep(5000);
}

const project = await get(`/api/v1/project/lookup?name=${encodeURIComponent(name)}&version=${encodeURIComponent(version)}`);
const violations = [];
for (let page = 1; ; page++) {
  const batch = await get(`/api/v1/violation/project/${project.uuid}?suppressed=false&pageSize=${PAGE}&pageNumber=${page}`);
  violations.push(...batch);
  if (batch.length < PAGE) break;
}
const m = await get(`/api/v1/metrics/project/${project.uuid}/current`).catch(() => null);

const ui = `${base.replace('dtrack-api.', 'dtrack.')}/projects/${project.uuid}`;
if (m) console.log(`Vulnerabilities: ${m.critical} critical, ${m.high} high, ${m.medium} medium, ${m.low} low (metrics may lag a few minutes)`);
const byState = { FAIL: [], WARN: [], INFO: [] };
for (const v of violations) {
  const c = v.component;
  const what = `${c.group ? c.group + '/' : ''}${c.name}@${c.version ?? '?'}`;
  byState[v.policyCondition.policy.violationState]?.push(`  ${v.policyCondition.policy.name.padEnd(30)} ${what}`);
}
for (const [state, rows] of Object.entries(byState)) {
  console.log(`\n${state}: ${rows.length}`);
  const unique = [...new Set(rows)].sort((a, b) => a.localeCompare(b));
  console.log(unique.slice(0, MAX_ROWS).join('\n'));
  if (unique.length > MAX_ROWS) console.log(`  … and ${unique.length - MAX_ROWS} more`);
}
console.log(`\nDetails: ${ui}`);
if (byState.FAIL.length) {
  console.error(`\n${byState.FAIL.length} FAIL policy violation(s). Fix them, or mark them in Dependency-Track (Audit Policy Violations) with a reason.`);
  process.exit(1);
}
