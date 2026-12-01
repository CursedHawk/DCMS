// Prints what a CycloneDX CBOM holds: its cryptographic-asset components by kind and name, and
// the source files they were found in, grouped by language. Never fails the job (a missing file
// only prints a note).
//   node scripts/ci/cbom-summary.mjs <bom.json>...
import { existsSync, readFileSync } from 'node:fs';
import { extname } from 'node:path';

const LANG = { '.cs': 'C#', '.ts': 'TypeScript', '.tsx': 'TypeScript', '.js': 'JavaScript', '.mjs': 'JavaScript', '.jsx': 'JavaScript' };

function* walk(components = []) {
  for (const c of components) {
    yield c;
    yield* walk(c.components);
  }
}

for (const file of process.argv.slice(2)) {
  console.log(`\n=== ${file}`);
  if (!existsSync(file)) {
    console.log('  (not produced)');
    continue;
  }
  const bom = JSON.parse(readFileSync(file, 'utf8'));
  const all = [...walk(bom.components)];
  const crypto = all.filter((c) => c.type === 'cryptographic-asset' || c.cryptoProperties);
  console.log(`  components: ${all.length}, cryptographic assets: ${crypto.length}`);

  const byKind = new Map();
  const byLang = new Map();
  for (const c of crypto) {
    const key = `${c.cryptoProperties?.assetType ?? '?'} ${c.name}`;
    byKind.set(key, (byKind.get(key) ?? 0) + 1);
    for (const o of c.evidence?.occurrences ?? []) {
      const lang = LANG[extname(String(o.location ?? '').split('#')[0])] ?? 'other';
      byLang.set(lang, (byLang.get(lang) ?? new Set()).add(o.location));
    }
  }
  for (const [key, n] of [...byKind].sort((a, b) => b[1] - a[1])) console.log(`    ${String(n).padStart(4)}  ${key}`);
  // shortcut: raw entries in the log until we know where dosai records source locations; drop then.
  for (const c of crypto) console.log(`    raw: ${JSON.stringify({ ...c, cryptoProperties: undefined }).slice(0, 700)}`);
  console.log('  found in:');
  if (byLang.size === 0) console.log('    (no source locations recorded)');
  for (const [lang, locations] of byLang) {
    console.log(`    ${lang}: ${locations.size} location(s)`);
    for (const l of [...locations].sort((a, b) => a.localeCompare(b)).slice(0, 15)) console.log(`      ${l}`);
  }
}
