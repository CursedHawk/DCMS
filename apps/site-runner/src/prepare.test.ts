import { readFileSync } from 'node:fs';
import { expect, it } from 'vitest';
import { BASE, fileForBrowser, needsRestart, packagesForBrowser, reached, SERVE_AT, startCommand } from './prepare';

const starter = (path: string) => readFileSync(new URL(`../../../packages/site-template-angular/template/${path}`, import.meta.url), 'utf8');
const files = { 'package.json': starter('package.json'), 'package-lock.json': starter('package-lock.json') };
const published = (name: string, version: string) => Promise.resolve({ dist: { tarball: `https://registry.npmjs.org/${name}/-/${version}.tgz`, integrity: `sha512-${name}` }, dependencies: { x: '1' } });

it('takes WebAssembly builds for native programs, and nothing that is for one processor or only the command line', async () => {
  const packages = await packagesForBrowser(files, published);
  const at = (path: string) => packages.find((one) => one.path === path);
  expect(at('node_modules/esbuild')).toMatchObject({ integrity: 'sha512-esbuild-wasm' });
  expect(at('node_modules/rollup')?.url).toContain('@rollup/wasm-node');
  expect(packages.some(({ path }) => /@esbuild\/|lmdb-|node_modules\/@angular\/cli/.test(path))).toBe(false);
  // What src/serve.ts asks for in the command line's place, and what the build itself does.
  for (const name of ['@angular-devkit/architect', '@angular-devkit/core', '@angular/build', '@angular/core', 'typescript', 'vite', 'rxjs']) expect(at(`node_modules/${name}`)).toBeDefined();
  expect(at('node_modules/@angular/core')).toMatchObject({ url: expect.stringContaining('registry.npmjs.org/@angular/core/'), integrity: expect.stringContaining('sha512-') });
});

it('finds a package the way Node does: the nearest copy', () => {
  const packages = {
    '': { dependencies: { a: '1' } },
    'node_modules/a': { version: '1', dependencies: { b: '2', c: '1' } },
    'node_modules/a/node_modules/b': { version: '2', dependencies: { c: '1' } },
    'node_modules/b': { version: '1' },
    'node_modules/c': { version: '1' },
  };
  expect([...reached(packages)].sort()).toEqual(['node_modules/a', 'node_modules/a/node_modules/b', 'node_modules/c']);
});

it('says what is missing without a lockfile', async () => {
  await expect(packagesForBrowser({ 'package.json': '{}' }, published)).rejects.toThrow('no package-lock.json');
});

it('starts the framework’s own server, under the path it is served from', () => {
  expect(startCommand(files)).toEqual([SERVE_AT, '4200']);
  expect(startCommand({ 'package.json': '{ "dependencies": { "vue": "3.0.0" } }' })).toEqual(expect.arrayContaining(['node_modules/vite/bin/vite.js', '--base', BASE]));
  const config = JSON.parse(fileForBrowser('angular.json', starter('angular.json'), '') as string) as { cli: unknown; projects: { site: { architect: { build: { options: Record<string, unknown> } } } } };
  expect(config.projects.site.architect.build.options).toMatchObject({ baseHref: BASE, browser: 'src/main.ts' });
  expect(config.cli).toMatchObject({ cache: { enabled: true } });
  expect(fileForBrowser('angular.json', '{ half', '')).toBe('{ half');
});

it('puts the console’s script first in the page, and touches nothing else', () => {
  expect(fileForBrowser('src/index.html', '<html><head lang="x"><title>T</title></head></html>', 'S')).toBe('<html><head lang="x"><script>S</script><title>T</title></head></html>');
  expect(fileForBrowser('src/app.html', '<head></head>', 'S')).toBe('<head></head>');
  const bytes = new Uint8Array([1, 2]);
  expect(fileForBrowser('public/a.png', bytes, 'S')).toBe(bytes);
});

it('restarts for what the server reads once', () => {
  expect(['package.json', 'angular.json', 'tsconfig.app.json', 'vite.config.ts'].every(needsRestart)).toBe(true);
  expect(['src/app/app.ts', 'src/package.json', 'index.html'].some(needsRestart)).toBe(false);
});
