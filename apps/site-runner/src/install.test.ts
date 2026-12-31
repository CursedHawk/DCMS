import { readdirSync, readFileSync } from 'node:fs';
import { gzipSync } from 'node:zlib';
import { afterEach, expect, it, vi } from 'vitest';
import { patch, processWorker, serviceWorker } from '../scripts/patch.mjs';
import { archive, install, TREE, untar, type Entry } from './install';
import { addressesIn } from './kept';

const encoder = new TextEncoder();

/** One file of a tarball, as npm packs it. */
function tarred(name: string, text: string, type = '0'): Uint8Array {
  const block = new Uint8Array(512 + Math.ceil(text.length / 512) * 512);
  block.set(encoder.encode(name), 0);
  block.set(encoder.encode(text.length.toString(8).padStart(11, '0')), 124);
  block.set(encoder.encode(type), 156);
  block.set(encoder.encode(text), 512);
  return block;
}
const tar = (...files: Uint8Array[]) => new Uint8Array(Buffer.concat([...files, new Uint8Array(1024)]));

function opened(bytes: Uint8Array): Record<string, { entry: Entry; text: string }> {
  const length = new DataView(bytes.buffer).getUint32(0, true);
  const { entries } = JSON.parse(new TextDecoder().decode(bytes.subarray(4, 4 + length))) as { entries: Entry[] };
  return Object.fromEntries(entries.map((entry) => [entry.p, { entry, text: entry.k === 'f' ? new TextDecoder().decode(bytes.subarray(4 + length + entry.o!, 4 + length + entry.o! + entry.l!)) : '' }]));
}

afterEach(() => vi.unstubAllGlobals());

it('unpacks a tarball without its folder, with long names, and never above it', () => {
  const long = `package/${'d/'.repeat(80)}x.js`;
  const record = ` path=${long}\n`;
  const files = [...untar(tar(tarred('package/a.js', 'A'), tarred('pax', `${record.length + 3}${record}`, 'x'), tarred('package/short', 'B'), tarred('package/../../evil', 'C'), tarred('package/dir/', '', '5')))];
  expect(files.map(({ path, bytes }) => [path, new TextDecoder().decode(bytes)])).toEqual([['a.js', 'A'], [long.slice('package/'.length), 'B']]);
});

it('makes the archive Vivari unpacks, with programs linked and everything listed', () => {
  const made = opened(archive([{ path: 'node_modules/@x/tool', version: '1', url: '', bin: { tool: './bin/run.js' } }], [[{ path: 'bin/run.js', bytes: encoder.encode('run') }, { path: 'empty.js', bytes: new Uint8Array() }]]));
  expect(made['node_modules/@x/tool/bin/run.js']).toMatchObject({ text: 'run', entry: { m: 0o755 } });
  expect(made['node_modules/.bin/tool'].entry).toMatchObject({ k: 'l', t: '../@x/tool/bin/run.js' });
  expect(made[TREE].text.split('\n')).toEqual(expect.arrayContaining(['d10 node_modules/@x', 'f13 node_modules/@x/tool/bin/run.js', 'f00 node_modules/@x/tool/empty.js']));
});

it('takes only the file the lockfile names', async () => {
  const packed = gzipSync(tar(tarred('package/a.js', 'A'), tarred('package/a.js.map', '{}')));
  vi.stubGlobal('fetch', () => Promise.resolve(new Response(packed)));
  const hash = Buffer.from(await crypto.subtle.digest('SHA-512', packed)).toString('base64');
  const one = { path: 'node_modules/a', version: '1', url: 'https://registry.npmjs.org/a.tgz' };
  const made = opened(await install([{ ...one, integrity: `sha512-${hash}` }], () => undefined));
  expect(Object.keys(made)).toContain('node_modules/a/a.js');
  expect(Object.keys(made)).not.toContain('node_modules/a/a.js.map');
  await expect(install([{ ...one, integrity: 'sha512-other' }], () => undefined)).rejects.toThrow('a is not the file package-lock.json names');
});

it('changes the pinned Vivari, and says so when it is worded differently', () => {
  const folder = new URL('../node_modules/@vivari/core/dist/assets/', import.meta.url);
  const read = (start: string) => readFileSync(new URL(readdirSync(folder).find((name) => name.startsWith(start))!, folder), 'utf8');
  expect(patch(read('process-worker'), processWorker)).toContain('.dcms-tree');
  expect(patch(read('sw.js'), serviceWorker)).toContain('__keptPage(event)');
  expect(() => patch('something else', serviceWorker)).toThrow('is not what scripts/patch.mjs changes');
});

it('finds what a page of the dev server loads', () => {
  expect(addressesIn(`import {a} from "/preview/4200/@fs/x/core.js?v=1"; const lazy = () => import('/preview/4200/lazy.js'); url(/preview/4200/a.png); base = "/preview/4200/"; other = "/api/x"`)).toEqual([
    '/preview/4200/@fs/x/core.js?v=1',
    '/preview/4200/lazy.js',
    '/preview/4200/a.png',
  ]);
});
