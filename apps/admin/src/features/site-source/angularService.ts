import loadAngular from '@angular/language-service/bundles/language-service.js';
import path from 'path-browserify';
import ts from 'typescript';
import * as stubs from '../../lib/node/stubs';
import { foldersIn, TS_LIBS } from './tsProject';

/**
 * Angular's language service (templates in `.ts` and `.html` files) over files held in memory.
 *
 * It is a plugin of TypeScript's own project service, the part of `tsserver` that keeps a program
 * current, so that is what runs here, with a host that reads the map it is given. Everything it
 * does not answer about a `.ts` file, TypeScript's service does.
 */

const NODE: Record<string, unknown> = { path, 'node:path': path, os: stubs, url: stubs, module: stubs, fs: stubs.default, assert: stubs.assert };
const PLUGIN = '@angular/language-service';
const CONFIG = '/tsconfig.json';
/** The site's own tsconfig, extended by the one the project is opened with. */
const SITE_CONFIG = '/tsconfig.site.json';

/** What the editor needs different from the build: tsProject.ts says why. */
const OVERRIDES = {
  extends: `.${SITE_CONFIG}`,
  compilerOptions: { noEmit: true, composite: false, declaration: false, skipLibCheck: true, noUnusedLocals: false, noUnusedParameters: false, noUncheckedSideEffectImports: false },
  include: ['**/*'],
  exclude: ['node_modules', 'dist'],
};

export interface SourceFile {
  /** Changes when the text does. */
  version: string | number;
  text(): string;
}

export interface AngularProject {
  /** Paths are absolute, from the project's root: `/src/main.ts`, `/node_modules/x/index.d.ts`. */
  update(files: ReadonlyMap<string, SourceFile>, libs: ReadonlyMap<string, string>): ts.LanguageService;
}

const LOGGER: ts.server.Logger = {
  close() {},
  hasLevel: () => false,
  loggingEnabled: () => false,
  perftrc() {},
  info() {},
  startGroup() {},
  endGroup() {},
  msg() {},
  getLogFileName: () => undefined,
};

const isSource = (file: string) => /\.[cm]?tsx?$/.test(file);

export function createAngularProject(): AngularProject {
  let files: ReadonlyMap<string, SourceFile> = new Map();
  let libs: ReadonlyMap<string, string> = new Map();
  let seen = new Map<string, string | number>();
  let current: { project: ts.server.Project; changed(file: string, kind: ts.FileWatcherEventKind): void; settle(): void } | undefined;

  const read = (file: string): string | undefined => {
    if (file === CONFIG) return JSON.stringify(OVERRIDES);
    if (file === SITE_CONFIG) return files.get(CONFIG)?.text() ?? '{}';
    return files.get(file)?.text() ?? libs.get(file) ?? TS_LIBS.get(file.slice(1));
  };

  function open(entry: string) {
    const watched = new Map<string, Set<ts.FileWatcherCallback>>();
    const folders = new Map<string, Set<ts.DirectoryWatcherCallback>>();
    const watch = <T>(all: Map<string, Set<T>>, key: string, callback: T): ts.FileWatcher => {
      const at = all.get(key) ?? new Set<T>();
      all.set(key, at.add(callback));
      return { close: () => void at.delete(callback) };
    };
    // What the service puts off until later is done when the next question needs it.
    let waiting = new Map<number, () => void>();
    let timers = 0;
    const later = (callback: (...args: unknown[]) => void, ...args: unknown[]) => {
      waiting.set(++timers, () => callback(...args));
      return timers;
    };
    const all = function* () {
      yield* files.keys();
      yield* libs.keys();
    };
    const known = new Set<string>(['/']);
    for (const file of all()) for (let dir = path.dirname(file); !known.has(dir); dir = path.dirname(dir)) known.add(dir);

    const host: ts.server.ServerHost = {
      args: [],
      newLine: '\n',
      useCaseSensitiveFileNames: true,
      write() {},
      writeFile() {},
      createDirectory() {},
      exit() {},
      readFile: read,
      fileExists: (file) => read(file) !== undefined,
      directoryExists: (dir) => known.has(dir.replace(/(.)\/$/, '$1')) || [...files.keys()].some((f) => f.startsWith(`${dir}/`)),
      getDirectories: (dir) => foldersIn(dir, all()),
      // Asked two things: the project's sources (its tsconfig's `include`), and what is right in one folder.
      readDirectory: (dir, _extensions, _exclude, include) =>
        include?.length === 1 && include[0] === '*.*' ? [...all()].filter((file) => path.dirname(file) === path.resolve('/', dir)) : [...files.keys()].filter(isSource),
      resolvePath: (p) => path.resolve('/', p),
      getCurrentDirectory: () => '/',
      // TypeScript's own declarations are looked for beside this.
      getExecutingFilePath: () => '/tsserver.js',
      watchFile: (file, callback) => watch(watched, file, callback),
      watchDirectory: (dir, callback) => watch(folders, dir.replace(/(.)\/$/, '$1'), callback),
      setTimeout: (callback, _ms, ...args) => later(callback, ...args),
      clearTimeout: (id: number) => void waiting.delete(id),
      setImmediate: (callback, ...args) => later(callback, ...args),
      clearImmediate: (id: number) => void waiting.delete(id),
      require: (_from, name) =>
        name === PLUGIN
          ? { module: loadAngular({ typescript: ts }, (id) => NODE[id]).initialize, error: undefined }
          : { module: undefined, error: new Error(`${name} is not available in the browser.`) },
    };
    const service = new ts.server.ProjectService({
      host,
      logger: LOGGER,
      cancellationToken: ts.server.nullCancellationToken,
      useSingleInferredProject: true,
      useInferredProjectPerProjectRoot: false,
      typingsInstaller: ts.server.nullTypingsInstaller,
      session: undefined,
      globalPlugins: [PLUGIN],
    });
    // Opened once so that the project exists. Closed, every file is read through the host.
    service.openClientFile(entry);
    service.closeClientFile(entry);
    const project = service.findProject(CONFIG);
    if (!project) throw new Error('The Angular project could not be opened.');
    return {
      project,
      changed(file: string, kind: ts.FileWatcherEventKind) {
        watched.get(file)?.forEach((callback) => callback(file, kind));
        if (kind === ts.FileWatcherEventKind.Changed) return;
        for (let dir = path.dirname(file); ; dir = path.dirname(dir)) {
          folders.get(dir)?.forEach((callback) => callback(file));
          if (dir === '/') break;
        }
      },
      settle() {
        while (waiting.size > 0) {
          const now = waiting;
          waiting = new Map();
          now.forEach((run) => run());
        }
        project.updateGraph();
      },
    };
  }

  return {
    update(nextFiles, nextLibs) {
      const { Created, Changed, Deleted } = ts.FileWatcherEventKind;
      const before = seen;
      // What a package or a tsconfig says is remembered in too many places to follow a change of it.
      const restart = libs !== nextLibs || [...nextFiles, ...before].some(([file]) => /\/tsconfig[^/]*\.json$/.test(file) && before.get(file) !== nextFiles.get(file)?.version);
      files = nextFiles;
      libs = nextLibs;
      seen = new Map([...files].map(([file, { version }]) => [file, version]));
      const entry = [...files.keys()].find((file) => isSource(file) && !file.endsWith('.d.ts'));
      if (!entry) throw new Error('The project has no TypeScript file.');
      if (restart || !current) {
        current?.project.close();
        current = open(entry);
      } else {
        for (const [file, version] of seen) if (before.get(file) !== version) current.changed(file, before.has(file) ? Changed : Created);
        for (const file of before.keys()) if (!seen.has(file)) current.changed(file, Deleted);
      }
      current.settle();
      return current.project.getLanguageService();
    },
  };
}
