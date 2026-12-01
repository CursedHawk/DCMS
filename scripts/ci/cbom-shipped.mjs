// Keeps a CBOM to shipped code: drops source locations under the given path prefixes and every
// cryptographic asset left with none, plus the dependency references to it. Needed because dosai
// ignores cdxgen's --exclude, so test fixtures (fake keys, test-only hashes) land in the CBOM.
//   node scripts/ci/cbom-shipped.mjs <bom.json> <prefix>...
import { readFileSync, writeFileSync } from 'node:fs';

const [file, ...prefixes] = process.argv.slice(2);
const bom = JSON.parse(readFileSync(file, 'utf8'));
const LOCATION_PROPS = new Set(['SrcFile', 'cdx:crypto:sourceLocation']);
const shipped = (path) => !prefixes.some((p) => String(path).startsWith(p));
const removed = new Set();

function prune(components = []) {
  return components.filter((c) => {
    if (c.components) c.components = prune(c.components);
    if (c.type !== 'cryptographic-asset') return true;
    const had = (c.properties ?? []).some((p) => LOCATION_PROPS.has(p.name));
    c.properties = (c.properties ?? []).filter((p) => !LOCATION_PROPS.has(p.name) || shipped(p.value));
    if (c.evidence?.occurrences) c.evidence.occurrences = c.evidence.occurrences.filter((o) => shipped(o.location));
    const left = c.properties.some((p) => LOCATION_PROPS.has(p.name));
    if (had && !left) removed.add(c['bom-ref']);
    return !(had && !left);
  });
}

bom.components = prune(bom.components);
if (bom.dependencies) {
  bom.dependencies = bom.dependencies
    .filter((d) => !removed.has(d.ref))
    .map((d) => ({
      ...d,
      ...(d.dependsOn && { dependsOn: d.dependsOn.filter((r) => !removed.has(r)) }),
      ...(d.provides && { provides: d.provides.filter((r) => !removed.has(r)) }),
    }));
}
writeFileSync(file, JSON.stringify(bom, null, 2));
console.log(`CBOM kept to shipped code: ${removed.size} test-only asset(s) dropped`);
