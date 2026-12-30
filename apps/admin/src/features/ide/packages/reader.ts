/**
 * Reads published packages for the editor, in the browser (ADR 0051): npm's archives for the type
 * checker and for ctrl+click, NuGet's for the C# service. The server only says which are installed.
 * An archive is written by strangers: it comes from the public registries only, is checked against
 * its hash before it is opened, and everything it unpacks to is counted. Nothing in it runs.
 */

/** One package a lock installs, as the server names it. */
export interface InstalledPackage {
  /** Where: `node_modules/@mui/material`. */
  path: string;
  name: string;
  version: string;
  /** Its archive's address, and the hash that has to be. */
  resolved: string;
  integrity: string;
}

export interface PackageTypes {
  files: Record<string, string>;
  /** Packages whose declarations could not be read or did not fit. */
  missing: string[];
  /** Whether some are missing because their registry did not answer, so asking again may help. */
  offline: boolean;
}

export interface PackageSource {
  name: string;
  version: string;
  /** The file an import of the package runs. */
  entry: string | null;
  files: string[];
  text: string | null;
}

const MB = 1024 * 1024;
const NPM = 'https://registry.npmjs.org/';
const NUGET = 'https://api.nuget.org/v3-flatcontainer/';
const MAX_ARCHIVE = 50 * MB;
const MAX_UNPACKED = 400 * MB;
const MAX_ENTRIES = 100_000;
const MAX_LISTED = 50_000;
const MAX_RECORD = 64 * 1024;
const MAX_TYPES = 12 * MB;
const MAX_TEXT = 2 * MB;
const MAX_ASSEMBLIES = 16 * MB;

type Bytes = Uint8Array<ArrayBuffer>;

/** Told how many of `total` packages are read, a part of one counting too, and which is being read. */
export type Report = (done: number, total: number, item: string) => void;

/** Adds the packages' parts up for `report`. */
function tally(packages: InstalledPackage[], report?: Report) {
  const parts = packages.map(() => 0);
  return (at: number, part: number) => {
    parts[at] = part;
    report?.(parts.reduce((sum, one) => sum + one, 0), parts.length, packages[parts.findIndex((one) => one < 1)]?.name ?? '');
  };
}

/** The registry did not answer: nothing is wrong with the package. */
class Offline extends Error {}

const get = (url: string) =>
  // The registry is told nothing of who is asking, or from which page.
  fetch(url, { credentials: 'omit', referrerPolicy: 'no-referrer', signal: AbortSignal.timeout(60_000) }).catch(() => {
    throw new Offline(`${new URL(url).host} did not answer. Try again in a minute.`);
  });

/** Passes bytes on until there are too many of them. */
function atMost(max: number, what: string, onBytes?: (total: number) => void): TransformStream<Bytes, Bytes> {
  let total = 0;
  return new TransformStream({
    transform(chunk, controller) {
      total += chunk.byteLength;
      if (total > max) throw new Error(`${what} at most ${max / MB} MB.`);
      onBytes?.(total);
      controller.enqueue(chunk);
    },
  });
}

const collect = async (stream: ReadableStream<Bytes>): Promise<Bytes> => new Uint8Array(await new Response(stream).arrayBuffer());
const streamOf = (bytes: Bytes) => new Blob([bytes]).stream() as ReadableStream<Bytes>;
const base64 = (bytes: Uint8Array) => {
  let text = '';
  for (let at = 0; at < bytes.length; at += 32_768) text += String.fromCharCode(...bytes.subarray(at, at + 32_768));
  return btoa(text);
};

async function isIntact(bytes: Bytes, integrity: string): Promise<boolean> {
  for (const [, size, hash] of integrity.matchAll(/(?:^|\s)sha(256|384|512)-([A-Za-z0-9+/]+=*)(?=\s|$)/g)) {
    if (base64(new Uint8Array(await crypto.subtle.digest(`SHA-${size}`, bytes))) === hash) return true;
  }
  return false;
}

async function download({ name, version, resolved, integrity }: Omit<InstalledPackage, 'path'>, onPart?: (part: number) => void): Promise<Bytes> {
  if (![NPM, NUGET].some((registry) => resolved.startsWith(registry))) throw new Error(`${name} does not come from a public registry.`);
  const response = await get(resolved);
  if (!response.ok || !response.body) throw new Error(`${resolved} answered ${response.status}.`);
  const size = Number(response.headers.get('content-length'));
  // Unpacking it is the rest.
  const arrived = (bytes: number) => size > 0 && onPart?.(0.9 * Math.min(1, bytes / size));
  const bytes = await collect(response.body.pipeThrough(atMost(MAX_ARCHIVE, 'A package is', arrived)));
  if (!(await isIntact(bytes, integrity))) throw new Error(`${name}@${version} is not what its hash says: refused.`);
  return bytes;
}

const text = (bytes: Uint8Array) => new TextDecoder().decode(bytes);

/** The files of an npm archive that `want` takes, by path in the package. */
export async function* untar(archive: Bytes, want: (path: string, size: number) => boolean, max = MAX_UNPACKED): AsyncGenerator<[path: string, bytes: Uint8Array]> {
  const reader = streamOf(archive)
    .pipeThrough(new DecompressionStream('gzip') as TransformStream<Bytes, Bytes>)
    .pipeThrough(atMost(max, 'A package unpacks to'))
    .getReader();
  let chunk: Uint8Array = new Uint8Array(0);
  /** The next `size` bytes, or null having skipped them: what a header claims is only set aside when it is wanted. */
  const read = async (size: number, keep: boolean): Promise<Uint8Array | null> => {
    const kept = keep ? new Uint8Array(size) : null;
    for (let have = 0; have < size; ) {
      if (chunk.length === 0) {
        const next = await reader.read();
        if (next.done) throw new Error('This package’s archive ends too early.');
        chunk = next.value;
      }
      const part = chunk.subarray(0, size - have);
      kept?.set(part, have);
      have += part.length;
      chunk = chunk.subarray(part.length);
    }
    return kept;
  };
  const string = (bytes: Uint8Array) => text(bytes.subarray(0, bytes.indexOf(0) < 0 ? bytes.length : bytes.indexOf(0)));

  try {
    let longName: string | undefined;
    for (let entries = 0; ; entries++) {
      if (entries > MAX_ENTRIES) throw new Error(`A package has at most ${MAX_ENTRIES} files.`);
      if (chunk.length === 0) {
        const next = await reader.read();
        if (next.done) return;
        chunk = next.value;
      }
      const header = (await read(512, true))!;
      if (header.every((byte) => byte === 0)) return;
      const octal = string(header.subarray(124, 136)).trim();
      if (!/^[0-7]*$/.test(octal)) throw new Error('This package’s archive cannot be read.');
      const size = parseInt(octal || '0', 8);
      const type = String.fromCharCode(header[156]);
      const padding = (512 - (size % 512)) % 512;
      if ('LKxg'.includes(type)) {
        if (size > MAX_RECORD) throw new Error('This package’s archive has a file name too long to be one.');
        const record = (await read(size, true))!;
        await read(padding, false);
        if (type === 'L') longName = string(record);
        // "27 path=package/a/long/name.js\n", its own length first, in bytes.
        for (let at = 0; type === 'x' && at < record.length; ) {
          const length = parseInt(text(record.subarray(at, at + 8)), 10);
          if (!(length > 0)) break;
          const path = /^\d+ path=([^]*)\n$/.exec(text(record.subarray(at, at + length)))?.[1];
          if (path) longName = path;
          at += length;
        }
        continue;
      }
      const prefix = string(header.subarray(257, 263)) === 'ustar' ? string(header.subarray(345, 500)) : '';
      const name = (longName ?? `${prefix && `${prefix}/`}${string(header.subarray(0, 100))}`).replaceAll('\\', '/');
      longName = undefined;
      const path = name.slice(name.indexOf('/') + 1);
      const wanted = (type === '0' || type === '\0') && path.length < name.length && !path.includes('..') && want(path, size);
      const bytes = await read(size, wanted);
      await read(padding, false);
      if (bytes) yield [path, bytes];
    }
  } finally {
    void reader.cancel().catch(() => {});
  }
}

/** The declarations and package.json of each package, by install path, in the order given until they are too many. */
export async function readTypes(packages: InstalledPackage[], report?: Report): Promise<PackageTypes> {
  const result: PackageTypes = { files: {}, missing: [], offline: false };
  let total = 0;
  const progress = tally(packages, report);
  const declarations = async (installed: InstalledPackage, index: number) => {
    const files: [string, string][] = [];
    let size = 0;
    const wanted = (path: string, bytes: number) => {
      if (path !== 'package.json' && !/\.d\.[cm]?ts$/.test(path)) return false;
      if ((size += bytes) > MAX_TYPES) throw new Error(`${installed.name} has too many declarations.`);
      return true;
    };
    for await (const [path, bytes] of untar(await download(installed, (part) => progress(index, part)), wanted)) files.push([`${installed.path}/${path}`, text(bytes)]);
    return { files, size };
  };
  for (let at = 0; at < packages.length; at += 6) {
    const batch = packages.slice(at, at + 6);
    const read = total < MAX_TYPES ? await Promise.allSettled(batch.map((one, i) => declarations(one, at + i).finally(() => progress(at + i, 1)))) : [];
    batch.forEach(({ name }, i) => {
      const one = read[i];
      if (one?.status === 'rejected' && one.reason instanceof Offline) result.offline = true;
      if (one?.status !== 'fulfilled' || total + one.value.size > MAX_TYPES) {
        result.missing.push(name);
        return;
      }
      total += one.value.size;
      for (const [path, content] of one.value.files) result.files[path] = content;
    });
  }
  return result;
}

const READABLE = /(?:^|\/)[^./]+$|\.(?:[cm]?[jt]s|[jt]sx|json|s?css|less|md|html|txt|vue|svelte)$/i;

interface Manifest {
  name: string;
  version: string;
  module?: unknown;
  main?: unknown;
  exports?: unknown;
  dist?: { tarball?: string; integrity?: string };
}

/** What an import gets from `exports`: `types` is a declaration, and `require` only when there is nothing else. */
function inExports(node: unknown, depth = 0): string | undefined {
  if (typeof node === 'string') return node;
  if (typeof node !== 'object' || node === null || depth > 5) return undefined;
  if (Array.isArray(node)) return inExports(node[0], depth + 1);
  for (const condition of ['import', 'module', 'browser', 'default', 'require']) {
    const found = inExports((node as Record<string, unknown>)[condition], depth + 1);
    if (found) return found;
  }
  return undefined;
}

export function entryOf({ exports, module, main }: Pick<Manifest, 'exports' | 'module' | 'main'>, files: ReadonlySet<string>): string | null {
  const root = typeof exports === 'object' && exports !== null && '.' in exports ? exports['.'] : exports;
  for (const named of [inExports(root), module, main, 'index.js']) {
    if (typeof named !== 'string') continue;
    const path = named.replace(/^\.\//, '');
    const found = [path, `${path}.js`, `${path.replace(/\/$/, '')}/index.js`].find((p) => files.has(p));
    if (found) return found;
  }
  return null;
}

interface OpenPackage {
  source: PackageSource;
  /** Every listed file; null for one too long to show. */
  texts: Map<string, Uint8Array | null>;
}

async function open(name: string, version: string, report?: Report): Promise<OpenPackage> {
  const response = await get(`${NPM}${encodeURIComponent(name)}/${encodeURIComponent(version)}`);
  if (response.status === 404) throw new Error(`There is no npm package ${name}@${version}.`);
  if (!response.ok) throw new Error(`npm answered ${response.status} for ${name}.`);
  const manifest = (await response.json()) as Manifest;
  const texts: OpenPackage['texts'] = new Map();
  const archive = await download({ name, version, resolved: manifest.dist?.tarball ?? '', integrity: manifest.dist?.integrity ?? '' }, (part) => report?.(part, 1, name));
  const wanted = (path: string, size: number) => {
    if (!READABLE.test(path)) return false;
    texts.set(path, null);
    return size <= MAX_TEXT;
  };
  for await (const [path, bytes] of untar(archive, wanted)) texts.set(path, bytes);
  const files = [...texts.keys()].sort();
  return { texts, source: { name, version: manifest.version, entry: entryOf(manifest, new Set(files)), files: files.slice(0, MAX_LISTED), text: null } };
}

/** The package being read: reading on usually stays in one, and a large one is too much to keep two of. */
let last: { key: string; opened: Promise<OpenPackage> } | undefined;

/** A published npm package's own files: their names, and with `file` that one's text. */
export async function readSource(name: string, version: string, file?: string, report?: Report): Promise<PackageSource> {
  const key = `${name}@${version}`;
  if (last?.key !== key) {
    const mine = (last = { key, opened: open(name, version, report) });
    mine.opened.catch(() => {
      if (last === mine) last = undefined;
    });
  }
  const { source, texts } = await last.opened;
  if (file === undefined) return source;
  const bytes = texts.get(file);
  if (bytes === null) throw new Error(`${file} is larger than ${MAX_TEXT / MB} MB, too long to show here.`);
  if (!bytes || bytes.includes(0)) throw new Error(`${key} has no readable file ${file}.`);
  return { ...source, files: [], text: text(bytes) };
}

// As script-runner picks a package's lib/ folder (PackageArchives.Libraries).
const FRAMEWORKS = [
  ...['net10.0', 'net9.0', 'net8.0', 'net7.0', 'net6.0', 'net5.0', 'netcoreapp3.1', 'netstandard2.1', 'netstandard2.0'],
  ...['netstandard1.6', 'netstandard1.5', 'netstandard1.4', 'netstandard1.3', 'netstandard1.2', 'netstandard1.1', 'netstandard1.0'],
];

/** A zip's files, by name; the archive's own directory says where each is. */
export function unzip(zip: Bytes): Map<string, (max: number) => Promise<Bytes>> {
  const view = new DataView(zip.buffer, zip.byteOffset, zip.byteLength);
  let end = zip.length - 22;
  while (end >= 0 && view.getUint32(end, true) !== 0x06054b50) end--;
  if (end < 0) throw new Error('This package is not a zip archive.');
  const files = new Map<string, (max: number) => Promise<Bytes>>();
  let at = view.getUint32(end + 16, true);
  for (let left = view.getUint16(end + 10, true); left > 0; left--) {
    if (view.getUint32(at, true) !== 0x02014b50) throw new Error('This package’s archive cannot be read.');
    const [method, size, name, extra, comment, local] = [
      view.getUint16(at + 10, true),
      view.getUint32(at + 20, true),
      view.getUint16(at + 28, true),
      view.getUint16(at + 30, true),
      view.getUint16(at + 32, true),
      view.getUint32(at + 42, true),
    ];
    files.set(text(zip.subarray(at + 46, at + 46 + name)), (max) => {
      const start = local + 30 + view.getUint16(local + 26, true) + view.getUint16(local + 28, true);
      const packed = streamOf(zip.subarray(start, start + size));
      const plain = method === 0 ? packed : packed.pipeThrough(new DecompressionStream('deflate-raw') as TransformStream<Bytes, Bytes>);
      return collect(plain.pipeThrough(atMost(max, 'Assemblies are')));
    });
    at += 46 + name + extra + comment;
  }
  return files;
}

/** The NuGet packages' assemblies, base64, for the C# service; `framework` names those it has already. */
export async function readAssemblies(packages: InstalledPackage[], framework: string[], report?: Report): Promise<string[]> {
  const known = new Set(framework.map((name) => name.toLowerCase()));
  const assemblies: string[] = [];
  let left = MAX_ASSEMBLIES;
  const progress = tally(packages, report);
  for (const [index, installed] of packages.entries()) {
    try {
      const files = unzip(await download(installed, (part) => progress(index, part)));
      const libraries = [...files.keys()].flatMap((path) => {
        const [, target, name] = /^lib\/([^/]+)\/([^/]+)\.dll$/i.exec(path) ?? [];
        return target ? [{ path, target: target.toLowerCase(), name: name.toLowerCase() }] : [];
      });
      const best = FRAMEWORKS.find((f) => libraries.some((l) => l.target === f));
      for (const { path } of libraries.filter((l) => l.target === best && !known.has(l.name))) {
        const bytes = await files.get(path)!(left);
        left -= bytes.length;
        assemblies.push(base64(bytes));
      }
    } catch {
      // The build says what is wrong with a package; the editor goes without it.
    }
    progress(index, 1);
  }
  return assemblies;
}
