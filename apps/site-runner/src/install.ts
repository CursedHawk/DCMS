import type { Package } from './prepare';

/**
 * A site's packages, downloaded and unpacked here into one archive that Vivari takes in one step.
 * Its own npm makes some 150,000 blocking calls to its file system for the same result.
 *
 * The archive is what Vivari.restore() reads (its kernel-host/dep-cache.js): the length and JSON of an
 * index, then the files. Like `npm ci --ignore-scripts`: what the lockfile names, checked against its hashes.
 */

export interface Entry {
  p: string;
  k: 'd' | 'f' | 'l';
  m: number;
  o?: number;
  l?: number;
  t?: string;
}

/** Everything in node_modules, for the processes that would otherwise ask file by file (scripts/patch.mjs). */
export const TREE = 'node_modules/.dcms-tree';
/** Read by nobody here, and a third of the bytes. */
const UNREAD = /\.(map|md|markdown|flow)$|\.node$/i;
/** As many as a browser keeps going at once over one connection without the rest timing out. */
const AT_ONCE = 32;

const decoder = new TextDecoder();
const encoder = new TextEncoder();

const field = (block: Uint8Array, at: number, length: number) => {
  const end = block.subarray(at, at + length).indexOf(0);
  return decoder.decode(block.subarray(at, at + (end < 0 ? length : end)));
};

/** The files of an npm tarball, unzipped, without the folder they are all in. */
export function* untar(tar: Uint8Array): Generator<{ path: string; bytes: Uint8Array }> {
  let long: string | undefined;
  for (let at = 0; at + 512 <= tar.length; ) {
    const header = tar.subarray(at, at + 512);
    if (header[0] === 0) return;
    const size = parseInt(field(header, 124, 12).trim(), 8) || 0;
    const bytes = tar.subarray(at + 512, at + 512 + size);
    at += 512 + Math.ceil(size / 512) * 512;
    const type = String.fromCharCode(header[156]);
    if (type === 'x') long = /(?:^|\n)\d+ path=([^\n]*)\n/.exec(decoder.decode(bytes))?.[1] ?? long;
    else if (type === 'L') long = field(bytes, 0, size);
    if (type === 'x' || type === 'L' || type === 'g') continue;
    const prefix = field(header, 257, 5) === 'ustar' ? field(header, 345, 155) : '';
    const name = long ?? (prefix ? `${prefix}/${field(header, 0, 100)}` : field(header, 0, 100));
    long = undefined;
    const path = name.split('/').filter((part) => part && part !== '.').slice(1);
    if ((type === '0' || type === '\0') && path.length > 0 && !path.includes('..')) yield { path: path.join('/'), bytes };
  }
}

const base64 = (bytes: ArrayBuffer) => btoa(String.fromCharCode(...new Uint8Array(bytes)));

async function download({ url, integrity, path }: Package): Promise<Uint8Array> {
  const name = path.slice(path.lastIndexOf('node_modules/') + 'node_modules/'.length);
  const response = await fetch(url).catch(() => fetch(url)); // A dropped connection is not the end of 400 downloads.
  if (!response.ok) throw new Error(`${name} could not be downloaded (${response.status}).`);
  const packed = await response.arrayBuffer();
  // Any one of the strongest kind, as npm has it; every lockfile of the last years says sha512.
  const hashes = (integrity ?? '').split(/\s+/).filter((hash) => hash.startsWith('sha512-'));
  if (hashes.length > 0 && !hashes.includes(`sha512-${base64(await crypto.subtle.digest('SHA-512', packed))}`)) throw new Error(`${name} is not the file package-lock.json names.`);
  return new Uint8Array(await new Response(new Blob([packed]).stream().pipeThrough(new DecompressionStream('gzip'))).arrayBuffer());
}

export async function install(packages: Package[], progress: (done: number, of: number) => void): Promise<Uint8Array> {
  const unpacked: Array<Array<{ path: string; bytes: Uint8Array }>> = [];
  let next = 0;
  let done = 0;
  await Promise.all(
    Array.from({ length: AT_ONCE }, async () => {
      while (next < packages.length) {
        const at = next++;
        unpacked[at] = [...untar(await download(packages[at]))].filter(({ path }) => !UNREAD.test(path));
        progress(++done, packages.length);
      }
    }),
  );
  return archive(packages, unpacked);
}

export function archive(packages: Package[], unpacked: Array<Array<{ path: string; bytes: Uint8Array }>>): Uint8Array {
  const folders = new Map<string, Entry>();
  const files = new Map<string, { entry: Entry; bytes: Uint8Array }>();
  const links = new Map<string, Entry>();
  const folder = (path: string) => {
    if (!path || folders.has(path)) return;
    folder(path.slice(0, Math.max(0, path.lastIndexOf('/'))));
    folders.set(path, { p: path, k: 'd', m: 0o755 });
  };
  const file = (path: string, bytes: Uint8Array) => {
    folder(path.slice(0, path.lastIndexOf('/')));
    files.set(path, { entry: { p: path, k: 'f', m: 0o644, l: bytes.length }, bytes });
  };
  packages.forEach(({ path }, i) => unpacked[i].forEach((f) => file(`${path}/${f.path}`, f.bytes)));
  for (const { path, bin } of packages) {
    const modules = path.slice(0, path.lastIndexOf('node_modules/') + 'node_modules'.length);
    for (const [name, target] of Object.entries(bin ?? {})) {
      const to = `${path}/${target.replace(/^\.?\//, '')}`;
      const program = files.get(to);
      if (!program || name.includes('/')) continue;
      program.entry.m = 0o755;
      folder(`${modules}/.bin`);
      const at = `${modules}/.bin/${name}`;
      if (!links.has(at)) links.set(at, { p: at, k: 'l', m: 0o777, t: `..${to.slice(modules.length)}` });
    }
  }
  const tree = [...folders.values(), ...[...files.values()].map(({ entry }) => entry)].map(({ p, k, m, l }) => `${k}${m === 0o755 ? 1 : 0}${l ?? 0} ${p}`);
  file(TREE, encoder.encode(tree.join('\n')));

  let offset = 0;
  for (const { entry, bytes } of files.values()) {
    entry.o = offset;
    offset += bytes.length;
  }
  const index = encoder.encode(JSON.stringify({ v: 1, entries: [...folders.values(), ...[...files.values()].map(({ entry }) => entry), ...links.values()] }));
  const out = new Uint8Array(4 + index.length + offset);
  new DataView(out.buffer).setUint32(0, index.length, true);
  out.set(index, 4);
  for (const { entry, bytes } of files.values()) out.set(bytes, 4 + index.length + entry.o!);
  return out;
}
