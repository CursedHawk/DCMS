// Prints what a CycloneDX CBOM holds: one line per cryptographic asset (kind, name, dosai's
// strength and reachability verdicts) and the source lines it was found at. Never fails the job
// (a missing file only prints a note).
//   node scripts/ci/cbom-summary.mjs <bom.json>...
import { existsSync, readFileSync } from 'node:fs';

function* walk(components = []) {
  for (const c of components) {
    yield c;
    yield* walk(c.components);
  }
}

const prop = (c, name) => (c.properties ?? []).filter((p) => p.name === name).map((p) => p.value);

for (const file of process.argv.slice(2)) {
  console.log(`\n=== ${file}`);
  if (!existsSync(file)) {
    console.log('  (not produced)');
    continue;
  }
  const bom = JSON.parse(readFileSync(file, 'utf8'));
  // The same asset can also appear nested under another component: count each bom-ref once.
  const crypto = new Map();
  for (const c of walk(bom.components)) {
    if (c.type !== 'cryptographic-asset' && !c.cryptoProperties) continue;
    const key = c['bom-ref'] ?? c.name;
    const seen = crypto.get(key);
    // Merge the copies' properties: a nested copy may carry fewer of them than the top-level one.
    crypto.set(key, seen ? { ...seen, properties: [...(seen.properties ?? []), ...(c.properties ?? [])] } : c);
  }
  console.log(`  cryptographic assets: ${crypto.size}`);
  for (const c of [...crypto.values()].sort((a, b) => a.name.localeCompare(b.name))) {
    const kind = c.cryptoProperties?.assetType ?? '?';
    const strength = prop(c, 'cdx:dosai:crypto:strength')[0] ?? '-';
    const r = prop(c, 'cdx:dosai:crypto:reachableFromEntryPoint');
    const reachable = r.includes('true') ? 'yes' : r.length ? 'no' : '?';
    const where = [...new Set(prop(c, 'cdx:crypto:sourceLocation'))].sort((a, b) => a.localeCompare(b));
    console.log(`\n  ${c.name}  (${kind}, strength: ${strength}, reachable from an endpoint: ${reachable})`);
    for (const w of where.slice(0, 20)) console.log(`      ${w}`);
    if (where.length > 20) console.log(`      … and ${where.length - 20} more`);
  }
}
