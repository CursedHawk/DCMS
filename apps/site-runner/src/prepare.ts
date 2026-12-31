/**
 * A site's project as it can run in the browser. The site itself is never changed: these are the
 * runner's own copies.
 */

export type Files = Record<string, string | Uint8Array>;

/** Where the site's dev server listens, and so where Vivari's service worker serves it from. */
export const PORT = 4200;
export const BASE = `/preview/${PORT}/`;

/** Native programs, and what does the same as WebAssembly under the same version number. */
const WASM: Record<string, string> = { esbuild: 'esbuild-wasm', rollup: '@rollup/wasm-node' };

interface LockEntry {
  version?: string;
  resolved?: string;
  integrity?: string;
  os?: string[];
  cpu?: string[];
  bin?: Record<string, string>;
  link?: boolean;
  inBundle?: boolean;
  dependencies?: Record<string, string>;
  devDependencies?: Record<string, string>;
  peerDependencies?: Record<string, string>;
  optionalDependencies?: Record<string, string>;
}
/** A published version as the npm registry describes it. */
export interface Published {
  dist: { tarball: string; integrity: string };
  bin?: Record<string, string>;
}
/** One package to put at `path` of the site. */
export interface Package {
  path: string;
  version: string;
  url: string;
  integrity?: string;
  bin?: Record<string, string>;
}

const text = (files: Files, path: string): string | undefined => {
  const file = files[path];
  return file instanceof Uint8Array ? new TextDecoder().decode(file) : file;
};

const parse = (files: Files, path: string): Record<string, unknown> => {
  try {
    return JSON.parse(text(files, path) ?? '') as Record<string, unknown>;
  } catch {
    throw new Error(`${path} could not be read.`);
  }
};

/** Angular's command line, and what src/serve.ts uses of its packages in its place. */
const CLI = '@angular/cli';
const CLI_PARTS = ['@angular-devkit/architect', '@angular-devkit/core'];

/**
 * The packages something of the site leads to, as Node would find them. More than half of an Angular
 * project's are there for its command line alone, which the preview does not run.
 */
export function reached(packages: Record<string, LockEntry>): Set<string> {
  const find = (from: string, name: string): string | undefined => {
    for (let at = from; ; at = at.slice(0, Math.max(0, at.lastIndexOf('/node_modules/')))) {
      const path = `${at && `${at}/`}node_modules/${name}`;
      if (packages[path]) return path;
      if (!at) return undefined;
    }
  };
  const found = new Set<string>();
  const follow = (from: string, names: string[]) => {
    for (const name of names) {
      const path = find(from, name);
      if (!path || found.has(path)) continue;
      if (!from && name === CLI) {
        follow(path, CLI_PARTS);
        continue;
      }
      found.add(path);
      const { dependencies, peerDependencies, optionalDependencies } = packages[path];
      follow(path, Object.keys({ ...dependencies, ...peerDependencies, ...optionalDependencies }));
    }
  };
  const { dependencies, devDependencies, optionalDependencies, peerDependencies } = packages[''] ?? {};
  follow('', Object.keys({ ...dependencies, ...devDependencies, ...optionalDependencies, ...peerDependencies }));
  return found;
}

/**
 * What package-lock.json names, with esbuild and Rollup swapped for their WebAssembly builds and
 * everything made for one processor left out.
 */
export async function packagesForBrowser(files: Files, published: (name: string, version: string) => Promise<Published>): Promise<Package[]> {
  if (files['package-lock.json'] === undefined) throw new Error('This site has no package-lock.json. Change any package in the Packages view and it gets one.');
  const { packages } = parse(files, 'package-lock.json') as { packages?: Record<string, LockEntry> };
  if (!packages) throw new Error('package-lock.json is of an npm older than 7. Change any package in the Packages view and it gets a newer one.');
  const needed = reached(packages);
  const wanted = Object.entries(packages).map(async ([path, entry]): Promise<Package | undefined> => {
    // What nothing here uses, what comes inside another package, and what is for one processor.
    if (!needed.has(path) || entry.inBundle || entry.os || entry.cpu) return undefined;
    if (entry.link || !entry.version) throw new Error(`${path} is a folder of this project, which the preview cannot install.`);
    const name = path.slice(path.lastIndexOf('node_modules/') + 'node_modules/'.length);
    const { version } = entry;
    if (WASM[name]) {
      // A second copy deeper down would be of another version: the one at the top serves both.
      if (path !== `node_modules/${name}`) return undefined;
      const { dist, bin } = await published(WASM[name], version);
      return { path, version, url: dist.tarball, integrity: dist.integrity, bin };
    }
    const url = entry.resolved ?? `https://registry.npmjs.org/${name}/-/${name.slice(name.indexOf('/') + 1)}-${version}.tgz`;
    return { path, version, url, integrity: entry.integrity, bin: entry.bin };
  });
  return (await Promise.all(wanted)).filter((one) => one !== undefined);
}

export const isAngular = (files: Files): boolean => {
  const { dependencies } = parse(files, 'package.json') as { dependencies?: Record<string, string> };
  return dependencies?.['@angular/core'] !== undefined;
};

/** Where the runner puts src/serve.ts. */
export const SERVE_AT = '/tmp/serve.cjs';

/** The site's own dev server, started by its own package rather than by a script that may do more. */
export function startCommand(files: Files): string[] {
  return isAngular(files)
    ? [SERVE_AT, String(PORT)]
    : ['node_modules/vite/bin/vite.js', '--port', String(PORT), '--host', '127.0.0.1', '--strictPort', '--base', BASE];
}

type AngularJson = { cli?: Record<string, unknown>; projects?: Record<string, { projectType?: string; architect?: Targets; targets?: Targets }> };
type Targets = { build?: { options?: Record<string, unknown> } };

/**
 * One file as the runner writes it: the page with the console's script in it, and an Angular project
 * told that it is served under BASE and may keep what it built.
 */
export function fileForBrowser(path: string, content: string | Uint8Array, script: string): string | Uint8Array {
  const source = content instanceof Uint8Array ? undefined : content;
  if (source === undefined) return content;
  if (/(^|\/)index\.html$/.test(path) && /<head[^>]*>/i.test(source)) return source.replace(/<head[^>]*>/i, (head) => `${head}<script>${script}</script>`);
  if (path !== 'angular.json') return content;
  try {
    const config = JSON.parse(source) as AngularJson;
    for (const project of Object.values(config.projects ?? {})) {
      const build = (project.architect ?? project.targets)?.build;
      if (build && project.projectType !== 'library') build.options = { ...build.options, baseHref: BASE };
    }
    // Off by itself in a browser. With it the packages are bundled once and kept, not at every opening.
    config.cli = { ...config.cli, cache: { enabled: true, environment: 'all' } };
    return JSON.stringify(config);
  } catch {
    return content; // Half typed: the dev server says so.
  }
}

/** A change to one of these is one the running dev server does not follow. */
export const needsRestart = (path: string): boolean => /^(package\.json|package-lock\.json|angular\.json|tsconfig[^/]*\.json|vite\.config\.[cm]?[jt]s)$/.test(path);
