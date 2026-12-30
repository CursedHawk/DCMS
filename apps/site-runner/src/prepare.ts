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
  name?: string;
  version?: string;
  resolved?: string;
  integrity?: string;
  os?: string[];
  cpu?: string[];
  bin?: Record<string, string>;
  dependencies?: Record<string, string>;
  [key: string]: unknown;
}
/** A published version as the npm registry describes it. */
export interface Published {
  dist: { tarball: string; integrity: string };
  bin?: Record<string, string>;
  dependencies?: Record<string, string>;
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

/**
 * package.json and package-lock.json with esbuild and Rollup swapped for their WebAssembly builds
 * and everything made for one processor left out.
 */
export async function lockForBrowser(files: Files, published: (name: string, version: string) => Promise<Published>): Promise<{ manifest: string; lock: string }> {
  if (files['package-lock.json'] === undefined) throw new Error('This site has no package-lock.json. Change any package in the Packages view and it gets one.');
  const manifest = parse(files, 'package.json');
  const lock = parse(files, 'package-lock.json') as { packages?: Record<string, LockEntry> };
  const overrides: Record<string, string> = {};
  const packages: Record<string, LockEntry> = {};
  for (const [path, entry] of Object.entries(lock.packages ?? {})) {
    if (entry.os || entry.cpu) continue;
    const { optionalDependencies: _, ...kept } = entry;
    const name = path.slice(path.lastIndexOf('node_modules/') + 'node_modules/'.length);
    const wasm = WASM[name];
    if (!wasm) {
      packages[path] = kept;
      continue;
    }
    // A second copy deeper down would be of another version: the one at the top serves both.
    if (path !== `node_modules/${name}` || !entry.version) continue;
    const { dist, bin, dependencies } = await published(wasm, entry.version);
    packages[path] = { name: wasm, version: entry.version, resolved: dist.tarball, integrity: dist.integrity, dev: entry.dev, bin, dependencies };
    overrides[name] = `npm:${wasm}@${entry.version}`;
  }
  return {
    manifest: JSON.stringify({ ...manifest, overrides: { ...(manifest.overrides as object | undefined), ...overrides } }),
    lock: JSON.stringify({ ...lock, packages }),
  };
}

export const isAngular = (files: Files): boolean => {
  const { dependencies } = parse(files, 'package.json') as { dependencies?: Record<string, string> };
  return dependencies?.['@angular/core'] !== undefined;
};

/** The site's own dev server, started by its own package rather than by a script that may do more. */
export function startCommand(files: Files): string[] {
  const at = ['--port', String(PORT), '--host', '127.0.0.1'];
  return isAngular(files)
    ? ['node_modules/@angular/cli/bin/ng.js', 'serve', ...at]
    : ['node_modules/vite/bin/vite.js', ...at, '--strictPort', '--base', BASE];
}

type AngularJson = { projects?: Record<string, { projectType?: string; architect?: Targets; targets?: Targets }> };
type Targets = { build?: { options?: Record<string, unknown> } };

/**
 * One file as the runner writes it: the page with the console's script in it, and an Angular project
 * told that it is served under BASE.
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
    return JSON.stringify(config);
  } catch {
    return content; // Half typed: the dev server says so.
  }
}

/** A change to one of these is one the running dev server does not follow. */
export const needsRestart = (path: string): boolean => /^(package\.json|package-lock\.json|angular\.json|tsconfig[^/]*\.json|vite\.config\.[cm]?[jt]s)$/.test(path);
