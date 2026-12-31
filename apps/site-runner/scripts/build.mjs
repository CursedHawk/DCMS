// The runner page: its own script, and Vivari as its package has it but for scripts/patch.mjs.
import { cp, mkdir, readdir, readFile, rm, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { build } from 'vite';
import { patch, processWorker, serviceWorker } from './patch.mjs';

const root = fileURLToPath(new URL('..', import.meta.url));
const dist = join(root, 'dist');

await rm(dist, { recursive: true, force: true });
await build({
  root,
  configFile: false,
  logLevel: 'warn',
  build: { target: 'es2022', copyPublicDir: false, lib: { entry: 'src/runner.ts', formats: ['es'], fileName: () => 'runner.js' } },
});
await cp(join(root, 'index.html'), join(dist, 'index.html'));

const vivari = join(root, 'node_modules/@vivari/core/dist');
await mkdir(join(dist, 'vv'), { recursive: true });
await cp(join(vivari, 'index.js'), join(dist, 'vv/index.js'));
// Its script names its workers from the origin's root, and a service worker's scope starts at its own folder.
await cp(join(vivari, 'assets'), join(dist, 'assets'), { recursive: true });
await writeFile(join(dist, 'sw.js'), patch(await readFile(join(vivari, 'assets/sw.js'), 'utf8'), serviceWorker));

const worker = (await readdir(join(dist, 'assets'))).find((name) => name.startsWith('process-worker'));
await writeFile(join(dist, 'assets', worker), patch(await readFile(join(dist, 'assets', worker), 'utf8'), processWorker));
