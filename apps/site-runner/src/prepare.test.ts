import { readFileSync } from 'node:fs';
import { expect, it } from 'vitest';
import { runInProcess } from './esbuildInProcess';
import { BASE, fileForBrowser, lockForBrowser, needsRestart, startCommand } from './prepare';

const starter = (path: string) => readFileSync(new URL(`../../../packages/site-template-angular/template/${path}`, import.meta.url), 'utf8');
const files = { 'package.json': starter('package.json'), 'package-lock.json': starter('package-lock.json') };
const published = (name: string, version: string) => Promise.resolve({ dist: { tarball: `https://registry.npmjs.org/${name}/-/${version}.tgz`, integrity: `sha512-${name}` }, dependencies: { x: '1' } });

it('swaps native programs for their WebAssembly builds in both files, and leaves out what is for one processor', async () => {
  const { manifest, lock } = await lockForBrowser(files, published);
  const packages = (JSON.parse(lock) as { packages: Record<string, { name?: string; version: string; os?: unknown; optionalDependencies?: unknown }> }).packages;
  expect(packages['node_modules/esbuild']).toMatchObject({ name: 'esbuild-wasm', integrity: 'sha512-esbuild-wasm' });
  expect(packages['node_modules/rollup']).toMatchObject({ name: '@rollup/wasm-node' });
  expect(Object.values(packages).some((p) => p.os || p.optionalDependencies)).toBe(false);
  expect(Object.keys(packages).some((p) => p.startsWith('node_modules/@esbuild/'))).toBe(false);
  expect(JSON.parse(manifest)).toMatchObject({
    dependencies: { '@angular/core': packages['node_modules/@angular/core'].version },
    overrides: { esbuild: `npm:esbuild-wasm@${packages['node_modules/esbuild'].version}`, rollup: `npm:@rollup/wasm-node@${packages['node_modules/rollup'].version}` },
  });
});

it('says what is missing without a lockfile', async () => {
  await expect(lockForBrowser({ 'package.json': '{}' }, published)).rejects.toThrow('no package-lock.json');
});

it('starts the framework’s own server, under the path it is served from', () => {
  expect(startCommand(files).slice(0, 2)).toEqual(['node_modules/@angular/cli/bin/ng.js', 'serve']);
  expect(startCommand({ 'package.json': '{ "dependencies": { "vue": "3.0.0" } }' })).toEqual(expect.arrayContaining(['node_modules/vite/bin/vite.js', '--base', BASE]));
  const config = JSON.parse(fileForBrowser('angular.json', starter('angular.json'), '') as string) as { projects: { site: { architect: { build: { options: Record<string, unknown> } } } } };
  expect(config.projects.site.architect.build.options).toMatchObject({ baseHref: BASE, browser: 'src/main.ts' });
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

it('knows an esbuild it cannot patch', () => {
  expect(runInProcess('let child = spawn();', '0.28.1')).toBeNull();
});
