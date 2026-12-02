#!/usr/bin/env node
// Links the root of a cdxgen BOM to the projects it found, in place: node sbom-link-root.mjs bom.json
//
// With more than one -t (dotnet + js), cdxgen nests the 40-odd workspace and .NET projects under
// metadata.component.components and leaves the root's dependsOn empty. Dependency-Track draws its
// dependency graph from that root, so the graph came out blank. Here the projects move to the
// top-level components and become the root's direct dependencies. Also names our own projects and fixes two licence gaps (below).
import { globSync, readFileSync, writeFileSync } from "node:fs";
import { basename } from "node:path";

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

// cdxgen names a .NET project after its AssemblyName (Dcms.Cli is `dcms`), which hides it from
// Dependency-Track's internal-component rule (^Dcms\.); our own projects get their project name.
const projectOf = new Map();
for (const csproj of globSync("{src,tests}/**/*.csproj")) {
  const assembly = /<AssemblyName>([^<]+)<\/AssemblyName>/.exec(readFileSync(csproj, "utf8"))?.[1];
  if (assembly) projectOf.set(assembly, basename(csproj, ".csproj"));
}
for (const c of [...bom.components, ...children]) {
  if (c.purl?.startsWith("pkg:nuget/") && projectOf.has(c.name)) c.name = projectOf.get(c.name);
}

// Two components Dependency-Track's licence policy would otherwise list as unknown:
// - a file cdxgen finds inside an npm package (esbuild-wasm/esbuild.wasm) is that package, which
//   is listed with its licence already, so the file entry goes;
// - Portable.BouncyCastle names its licence "Bouncy Castle Licence", which is the MIT text.
const npm = new Set(bom.components.filter((c) => c.purl?.startsWith("pkg:npm/")).map((c) => c.name));
const inNpmPackage = (c) => {
  const path = c.purl?.startsWith("pkg:generic/") && new URL(`x:${c.purl}`).searchParams.get("path");
  return Boolean(path) && npm.has(path.split("/")[0]);
};
const dropped = new Set(bom.components.filter(inNpmPackage).map((c) => c["bom-ref"]));
bom.components = bom.components.filter((c) => !dropped.has(c["bom-ref"]));
bom.dependencies = bom.dependencies.filter((d) => !dropped.has(d.ref));
for (const d of bom.dependencies) if (d.dependsOn) d.dependsOn = d.dependsOn.filter((r) => !dropped.has(r));
for (const c of bom.components) {
  if (c.purl?.startsWith("pkg:nuget/Portable.BouncyCastle@")) c.licenses = [{ license: { id: "MIT" } }];
}

writeFileSync(file, JSON.stringify(bom));
console.log(`root ${root["bom-ref"]} -> ${entry.dependsOn.length} projects`);
