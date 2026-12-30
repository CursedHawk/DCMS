import { createHash } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { transformWithEsbuild, type Plugin } from 'vite';

const NODE = new Set(['fs', 'module', 'os', 'url', 'assert', 'node:path', 'path']);
const FROM = /[\\/]@angular[\\/](compiler-cli|language-service)[\\/]/;

/** The rest of what the service's bundle takes from Node: it times itself, and looks where it is. */
const SELF = "const __filename = '/language-service.js'; const process = { hrtime: () => [0, 0], memoryUsage: () => ({ heapUsed: 0 }), cwd: () => '/', env: {} };\n";

const SERVICE = /[\\/]language-service[\\/]bundles[\\/]language-service\.js$/;

/** The service's bundle, a function that hands itself to `module.exports`, as an ES module. */
function asModule(code: string): string {
  const from = 'module.exports = function(provided) {';
  if (!code.includes(from)) throw new Error('@angular/language-service changed how its bundle is written: see vite-plugin-angular.ts.');
  // Two thirds of the file is a source map in one comment, more than Vite's own plugins can scan.
  const end = code.lastIndexOf('//# sourceMappingURL=');
  return SELF + code.slice(0, end < 0 ? undefined : end).replace(from, 'export default function(provided, require) {').replace(/^};$/m, '}');
}

/**
 * Lets Angular's compiler and language service, made for Node, load in the editor's workers: their
 * Node imports become stubs, and the service's bundle a module taking `require` as an argument.
 */
export function angularInBrowser(): Plugin {
  const stubs = fileURLToPath(new URL('./src/lib/node/stubs.ts', import.meta.url));
  return {
    name: 'dcms-angular-in-browser',
    enforce: 'pre',
    async resolveId(id, importer) {
      if (!importer || !FROM.test(importer) || !NODE.has(id)) return null;
      return id.endsWith('path') ? await this.resolve('path-browserify', stubs, { skipSelf: true }) : stubs;
    },
    async load(id) {
      const file = id.replace(/\?.*/, '');
      return SERVICE.test(file) ? { code: asModule(await readFile(file, 'utf8')), map: null } : null;
    },
  };
}

/** What the workers have in common, by the name they import it with. */
const SHARED: Record<string, { as: string; adapt: (code: string) => string }> = {
  typescript: { as: 'typescript', adapt: (code) => `${code}\nexport default ts;` },
  '@angular/language-service/bundles/language-service.js': { as: 'angular-language-service', adapt: asModule },
};

const made = new Map<string, Promise<{ name: string; code: string }>>();

/**
 * In a build, TypeScript and Angular's service become a file each, which every worker imports.
 *
 * Every worker is a bundle of its own. With them inside, Rollup held TypeScript's nine megabytes once
 * for each, and two builds at a time took all of a runner's memory; a browser downloaded it as often.
 */
export function sharedByWorkers(): Plugin {
  let folder = '';
  const file = (id: string, path: string) => {
    const known = made.get(id);
    if (known) return known;
    const making = readFile(path, 'utf8').then(async (source) => {
      const { code } = await transformWithEsbuild(SHARED[id].adapt(source), path, { minify: true, sourcemap: false });
      return { name: `${SHARED[id].as}-${createHash('sha256').update(code).digest('base64url').slice(0, 8)}.js`, code };
    });
    made.set(id, making);
    return making;
  };
  return {
    name: 'dcms-shared-by-workers',
    enforce: 'pre',
    apply: 'build',
    configResolved(config) {
      folder = `${config.base}${config.build.assetsDir}/`;
    },
    async resolveId(id, importer) {
      if (!Object.hasOwn(SHARED, id)) return null;
      const found = await this.resolve(id, importer, { skipSelf: true });
      if (!found) return null;
      const { name, code } = await file(id, found.id.replace(/\?.*/, ''));
      this.emitFile({ type: 'asset', fileName: `${folder.slice(1)}${name}`, source: code });
      return { id: folder + name, external: 'absolute' };
    },
  };
}
