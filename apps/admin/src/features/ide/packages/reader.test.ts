import { Blob } from 'node:buffer';
import { deflateRawSync } from 'node:zlib';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { entryOf, readAssemblies, readSource, readTypes, untar } from './reader';
import { integrityOf, npmPackage, tar, type TarEntry } from './testArchive';

type Bytes = Uint8Array<ArrayBuffer>;
const served = new Map<string, Buffer | string>();
const fetched = vi.fn((url: string) => {
  const body = served.get(url);
  if (body === undefined) return Promise.reject(new TypeError('Failed to fetch'));
  return Promise.resolve(new Response(typeof body === 'string' ? body : new Uint8Array(body)));
});
vi.stubGlobal('fetch', fetched);
// jsdom's has no stream().
vi.stubGlobal('Blob', Blob);
afterEach(() => {
  served.clear();
  fetched.mockClear();
});

function publish(name: string, version: string, files: Record<string, string>, manifest: object = {}) {
  const { archive, installed } = npmPackage(name, version, files);
  served.set(installed.resolved, archive);
  served.set(`https://registry.npmjs.org/${encodeURIComponent(name)}/${version}`, JSON.stringify({ name, version, dist: { tarball: installed.resolved, integrity: installed.integrity }, ...manifest }));
  return installed;
}

async function unpack(entries: TarEntry[]) {
  const found: Record<string, string> = {};
  for await (const [path, bytes] of untar(new Uint8Array(tar(entries)) as Bytes, () => true)) found[path] = new TextDecoder().decode(bytes);
  return found;
}

describe('untar', () => {
  it('finds files whatever way their names are written, and nothing outside the package', async () => {
    const long = `package/${'deep/'.repeat(30)}ž.js`;
    const record = (path: string) => {
      const rest = ` path=${path}\n`;
      let length = Buffer.byteLength(rest) + 1;
      while (String(length).length + Buffer.byteLength(rest) !== length) length++;
      return `${length}${rest}`;
    };
    expect(
      await unpack([
        { name: 'package/a.js', content: 'a' },
        { name: 'x', type: 'x', content: `11 mtime=1\n${record(long)}` },
        { name: 'cut', content: 'pax' },
        { name: 'L', type: 'L', content: `${long.replace('ž', 'gnu')}\0` },
        { name: 'cut', content: 'gnu' },
        { name: 'package/../../etc/passwd', content: 'no' },
        { name: 'package/link', type: '2' },
        { name: 'other/b.js', content: 'b'.repeat(1025) },
        { name: 'loose.js', content: 'no' },
      ]),
    ).toEqual({ 'a.js': 'a', [long.slice(8)]: 'pax', [long.slice(8).replace('ž', 'gnu')]: 'gnu', 'b.js': 'b'.repeat(1025) });
  });

  it.each(['L', 'K', 'x', 'g'])('refuses a %s record said to be huge before setting memory aside', async (type) => {
    await expect(unpack([{ name: 'r', type, size: 1.5 * 2 ** 30 }])).rejects.toThrow('too long');
  });

  it('stops at what it may unpack to, and at a file that is not all there', async () => {
    const read = async () => {
      for await (const [path] of untar(new Uint8Array(tar([{ name: 'package/zeros', content: Buffer.alloc(5 * 2 ** 20) }])) as Bytes, () => false, 4 * 2 ** 20)) expect(path).toBeNull();
    };
    await expect(read()).rejects.toThrow('unpacks to at most 4 MB');
    await expect(unpack([{ name: 'package/a.js', content: 'a', size: 9999 }])).rejects.toThrow('ends too early');
  });
});

describe('readTypes', () => {
  it('reads declarations only, of what the hash says, from a registry', async () => {
    const good = publish('good', '1.0.0', { 'package.json': '{}', 'index.d.ts': 'good', 'b.d.mts': 'b', 'index.js': 'no' });
    const nested = { ...publish('nested', '1.0.0', { 'index.d.ts': 'nested' }), path: 'node_modules/good/node_modules/nested' };
    const changed = { ...publish('changed', '1.0.0', { 'index.d.ts': 'x' }), integrity: integrityOf(Buffer.from('else')) };
    const unhashed = { ...publish('unhashed', '1.0.0', { 'index.d.ts': 'x' }), integrity: 'sha1-abc' };
    const inside = { ...good, name: 'inside', resolved: 'https://10.0.0.1/inside.tgz' };
    const big = publish('big', '1.0.0', { 'index.d.ts': 'x'.repeat(13 * 1024 * 1024) });

    const read = await readTypes([changed, good, unhashed, inside, big, nested]);
    expect(read.files).toEqual({
      'node_modules/good/package.json': '{}',
      'node_modules/good/index.d.ts': 'good',
      'node_modules/good/b.d.mts': 'b',
      'node_modules/good/node_modules/nested/index.d.ts': 'nested',
    });
    expect(read.missing).toEqual(['changed', 'unhashed', 'inside', 'big']);
    expect(read.offline).toBe(false);
    expect(fetched.mock.calls.map(([url]) => url)).not.toContain('https://10.0.0.1/inside.tgz');
  });

  it('tells how far it is, parts of a package included', async () => {
    const [one, two] = [publish('one', '1.0.0', { 'index.d.ts': 'x' }), publish('two', '1.0.0', { 'index.d.ts': 'y' })];
    const sized = (url: string) => {
      const archive = served.get(url) as Buffer;
      return Promise.resolve(new Response(new Uint8Array(archive), { headers: { 'content-length': String(archive.length) } }));
    };
    fetched.mockImplementationOnce(sized).mockImplementationOnce(sized);
    const report = vi.fn<(done: number, total: number, item: string) => void>();
    await readTypes([one, two], report);
    const done = report.mock.calls.map(([d]) => d);
    expect(done[0]).toBeCloseTo(0.9);
    expect(done).toEqual([...done].sort((a, b) => a - b));
    expect(done.at(-1)).toBe(2);
    // The one still on its way, not the one that just arrived.
    expect(report.mock.calls.at(-1)?.slice(1)).toEqual([2, '']);
    for (const [d, , item] of report.mock.calls.slice(0, -1)) expect(d < 2 && item).toBeTruthy();
  });

  it('says when a registry did not answer', async () => {
    const { installed } = npmPackage('gone', '1.0.0', {});
    expect(await readTypes([installed])).toEqual({ files: {}, missing: ['gone'], offline: true });
  });
});

describe('readSource', () => {
  it('lists what can be read and reads it, unpacking once', async () => {
    const name = '@acme/lib';
    publish(name, '1.2.0', { 'dist/index.mjs': 'export {}', LICENSE: 'MIT', 'logo.png': 'x', 'blob.js': 'a\0b', 'big.js': 'x'.repeat(2 * 1024 * 1024 + 1) }, { exports: { '.': { types: './x.d.ts', import: './dist/index.mjs' } } });
    expect(await readSource(name, '1.2.0')).toEqual({ name, version: '1.2.0', entry: 'dist/index.mjs', files: ['LICENSE', 'big.js', 'blob.js', 'dist/index.mjs'], text: null });
    expect((await readSource(name, '1.2.0', 'dist/index.mjs')).text).toBe('export {}');
    expect(fetched).toHaveBeenCalledTimes(2);
    await expect(readSource(name, '1.2.0', 'big.js')).rejects.toThrow('too long to show');
    await expect(readSource(name, '1.2.0', 'blob.js')).rejects.toThrow('no readable file');
    await expect(readSource(name, '1.2.0', 'logo.png')).rejects.toThrow('no readable file');
  });

  it('asks again after a failure', async () => {
    await expect(readSource('later', '1.0.0')).rejects.toThrow('registry.npmjs.org did not answer');
    publish('later', '1.0.0', { 'index.js': '' });
    expect((await readSource('later', '1.0.0')).entry).toBe('index.js');
  });
});

describe('entryOf', () => {
  it.each([
    ['import before require, never types', { exports: { types: './a.d.ts', require: './a.cjs', import: { types: './b.d.ts', default: './a.mjs' } } }, 'a.mjs'],
    ['a string', { exports: './a.cjs' }, 'a.cjs'],
    ['the module build before main', { module: 'a.mjs', main: 'a.cjs' }, 'a.mjs'],
    ['a folder', { main: './lib/' }, 'lib/index.js'],
    ['a name without its extension, when exports lead nowhere', { exports: { '.': './gone.js' }, main: './plain' }, 'plain.js'],
    ['nothing', {}, null],
  ])('%s', (_, manifest, entry) => expect(entryOf(manifest, new Set(['a.mjs', 'a.cjs', 'lib/index.js', 'plain.js']))).toBe(entry));
});

describe('readAssemblies', () => {
  function nupkg(files: Record<string, string>) {
    const parts: Buffer[] = [];
    const directory: Buffer[] = [];
    let offset = 0;
    Object.entries(files).forEach(([name, content], i) => {
      const method = i % 2 === 0 ? 8 : 0; // Deflated and stored, as both occur.
      const data = method ? deflateRawSync(content) : Buffer.from(content);
      const local = Buffer.alloc(30);
      local.writeUInt32LE(0x04034b50, 0);
      local.writeUInt16LE(name.length, 26);
      const central = Buffer.alloc(46);
      central.writeUInt32LE(0x02014b50, 0);
      central.writeUInt16LE(method, 10);
      central.writeUInt32LE(data.length, 20);
      central.writeUInt16LE(name.length, 28);
      central.writeUInt32LE(offset, 42);
      parts.push(local, Buffer.from(name), data);
      directory.push(central, Buffer.from(name));
      offset += 30 + name.length + data.length;
    });
    const end = Buffer.alloc(22);
    end.writeUInt32LE(0x06054b50, 0);
    end.writeUInt16LE(Object.keys(files).length, 10);
    end.writeUInt32LE(offset, 16);
    return Buffer.concat([...parts, ...directory, end]);
  }
  const install = (name: string, archive: Buffer) => {
    const resolved = `https://api.nuget.org/v3-flatcontainer/${name}/1.0.0/${name}.1.0.0.nupkg`;
    served.set(resolved, archive);
    return { path: `nuget/${name}/1.0.0`, name, version: '1.0.0', resolved, integrity: integrityOf(archive) };
  };

  it('takes the best framework folder, without the framework’s own, and passes over a broken package', async () => {
    const money = nupkg({ 'lib/netstandard2.0/Tiny.dll': 'old', 'lib/net8.0/Tiny.dll': 'new', 'lib/net8.0/System.Runtime.dll': 'own', 'lib/net8.0/Tiny.xml': 'doc', 'lib/net8.0/cs/Tiny.resources.dll': 'res', 'lib/net472/Tiny.dll': 'win' });
    const found = await readAssemblies([install('broken', Buffer.from('not a zip')), install('money', money)], ['system.runtime']);
    expect(found.map((a) => atob(a))).toEqual(['new']);
  });
});
