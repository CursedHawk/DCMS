// ADR 0047: each built-in plugin's admin screens as a standalone bundle, as an installed plugin's
// are built (dcmsPluginAdmin). The console compiles the current screens in; these bundles go into
// the plugin's released package, so an app pinned to an older major keeps that version's screens.
//
//   node packages/plugin-ui/scripts/build-builtin-bundles.mjs [outDir]   (default .ci-plugin-admin)
//
// Writes <outDir>/<PluginAssembly>/index.js (+ index.css).
import { existsSync, readdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { build } from 'vite';
import { dcmsPluginAdmin } from '../src/vite.ts';

const root = resolve(import.meta.dirname, '../../..');
const out = resolve(root, process.argv[2] ?? '.ci-plugin-admin');
const plugins = join(root, 'src/Plugins');

let built = 0;
for (const name of readdirSync(plugins).sort()) {
  const admin = join(plugins, name, 'admin');
  const entry = join(admin, 'src/index.tsx');
  if (!existsSync(entry)) continue;
  const config = dcmsPluginAdmin({ entry, outDir: join(out, name) });
  await build({ ...config, root: admin, configFile: false, logLevel: 'warn' });
  built++;
}
console.log(`Built ${built} plugin admin bundles into ${out}.`);
