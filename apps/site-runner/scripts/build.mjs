// The runner page: its own script, Vivari as its package has it, and npm packed the way Vivari reads it.
import { cp, mkdir, readdir, readFile, rm, writeFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { dirname, join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import { gzipSync } from 'node:zlib';
import { build } from 'vite';

const root = fileURLToPath(new URL('..', import.meta.url));
const dist = join(root, 'dist');
const require = createRequire(import.meta.url);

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
await cp(join(vivari, 'assets/sw.js'), join(dist, 'sw.js'));

await mkdir(join(dist, 'vendor'), { recursive: true });
await writeFile(join(dist, 'vendor/npm-pack.bin'), await packNpm(dirname(require.resolve('npm/package.json'))));

/** Vivari's archive format (its scripts/vendor-npm.mjs): length and JSON of the index, then the files, gzipped. */
async function packNpm(folder) {
  const { version } = JSON.parse(await readFile(join(folder, 'package.json'), 'utf8'));
  const paths = (await readdir(folder, { recursive: true, withFileTypes: true })).filter((e) => e.isFile()).map((e) => relative(folder, join(e.parentPath, e.name)));
  const contents = await Promise.all(paths.sort().map((path) => readFile(join(folder, path))));
  let offset = 0;
  const files = paths.map((p, i) => {
    const entry = { p, o: offset, l: contents[i].length };
    offset += entry.l;
    return entry;
  });
  const header = Buffer.from(JSON.stringify({ version, files }));
  const length = Buffer.alloc(4);
  length.writeUInt32LE(header.length);
  return gzipSync(Buffer.concat([length, header, ...contents]), { level: 9 });
}
