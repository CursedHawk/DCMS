#!/usr/bin/env node
// Links the root of a cdxgen BOM to the projects it found, in place: node sbom-link-root.mjs bom.json
//
// With more than one -t (dotnet + js), cdxgen nests the 40-odd workspace and .NET projects under
// metadata.component.components and leaves the root's dependsOn empty. Dependency-Track draws its
// dependency graph from that root, so the graph came out blank. Here the projects move to the
// top-level components and become the root's direct dependencies.
import { readFileSync, writeFileSync } from "node:fs";

const file = process.argv[2];
const bom = JSON.parse(readFileSync(file, "utf8"));
const root = bom.metadata.component;
const children = root.components ?? [];
delete root.components;

bom.components ??= [];
const known = new Set(bom.components.map((c) => c["bom-ref"]));
for (const c of children) if (!known.has(c["bom-ref"])) bom.components.push(c);

bom.dependencies ??= [];
let entry = bom.dependencies.find((d) => d.ref === root["bom-ref"]);
if (!entry) bom.dependencies.push((entry = { ref: root["bom-ref"], dependsOn: [] }));
entry.dependsOn = [...new Set([...(entry.dependsOn ?? []), ...children.map((c) => c["bom-ref"])])];

if (entry.dependsOn.length === 0) throw new Error(`${file}: the root still depends on nothing`);
writeFileSync(file, JSON.stringify(bom));
console.log(`root ${root["bom-ref"]} -> ${entry.dependsOn.length} projects`);
