import type * as esbuild from 'esbuild-wasm';
import { base64ToBytes, bytesToBase64, isBinaryPath, mimeOf } from '../../site-source/binary';
import { expandImportGlobs } from './importGlob';
import type { AngularCompiler } from './angular';
import { basePackage, lockPathOf, lockedPackages, lockedUrl, unlockedUrl } from './packages';

// React Router's browser/hash history needs a real document URL. A preview
// iframe is srcdoc (URL "about:srcdoc", history mutation forbidden), so a
// createBrowserRouter app matches no route and 404s. We swap these routers for
// an in-memory one pinned to "/" via a shim module (see the rr-shim onLoad).
const ROUTER_PKGS = new Set(['react-router', 'react-router-dom']);
// Where an Angular app is started from: ng-shim gives it an address in memory for the same reason.
const NG_START = new Set(['@angular/platform-browser', '@angular/platform-browser-dynamic']);
/** The entry of an Angular preview; see ngEntry. */
export const NG_ENTRY = 'dcms-angular-entry';

// Marks the shim's own import of the router it stands in for.
const REAL = 'dcms-real:';

const LOADER_BY_EXT: Record<string, esbuild.Loader> = {
  ts: 'ts',
  tsx: 'tsx',
  js: 'js',
  jsx: 'jsx',
  mjs: 'js',
  cjs: 'js',
  json: 'json',
  css: 'css',
  svg: 'dataurl', // SVG is stored as text but a JS import of it should be a data URL
};

function loaderFor(path: string): esbuild.Loader {
  // Binary assets (base64 in the map) imported from JS become inline data URLs.
  if (isBinaryPath(path)) return 'dataurl';
  const ext = path.slice(path.lastIndexOf('.') + 1).toLowerCase();
  return LOADER_BY_EXT[ext] ?? 'text';
}

/** A stylesheet of a package, by the specifier the site names it with. */
export type PackageStyles = Map<string, { url: string; css: string }>;

// What the platform's own bundle would leave empty: Vite gives a browser no Node modules, where
// esm.sh substitutes them, so a preview could work where the published site does not.
const NODE_MODULE = /^\/node\/(?!process\.)([\w/]+)\.m?js$/;

interface CdnFile {
  ok: boolean;
  status: number;
  type: string;
  /** Where it was found after redirects: what its own relative addresses are relative to. */
  url: string;
  text: string;
}

// A published version never changes, and a package can be hundreds of modules: a rebuild a few
// seconds later asks for all of them again.
const fetched = new Map<string, Promise<CdnFile>>();

const isConsole = (url: string) => url !== '' && new URL(url).origin === globalThis.location?.origin;

/** Set by the worker: called for every package file that arrives. */
export const arrivals = { onFile: () => {} };

function cdn(url: string): Promise<CdnFile> {
  const known = fetched.get(url);
  if (known) return known;
  // The address can come from the site's own files, and what is fetched ends up in the preview,
  // which runs their code: never as the person signed in here, and never from the console itself.
  const file = fetch(url, { credentials: 'omit', referrerPolicy: 'no-referrer' }).then(async (res) => {
    if (isConsole(url) || isConsole(res.url)) throw new Error(`${url} is the console's own address, which a site cannot import.`);
    return { ok: res.ok, status: res.status, type: res.headers.get('content-type') ?? '', url: res.url || url, text: await res.text() };
  });
  fetched.set(url, file);
  // Only what arrived is kept: the next build asks again for the rest.
  file.then((f) => (f.ok ? arrivals.onFile() : fetched.delete(url)), () => fetched.delete(url));
  return file;
}

/** The project's files, and the packages they import at the versions the site has. */
export function vfsPlugin(
  files: Record<string, string>,
  versions: Record<string, string>,
  styles: PackageStyles,
  angular?: { compiler: AngularCompiler; entry: string; polyfills: readonly string[] },
): esbuild.Plugin {
  const locked = lockedPackages(files);
  // Which installed package a CDN module belongs to: what its own imports are looked up from.
  const owners = new Map<string, string>();
  const nodeWarned = new Set<string>();
  const ownFile = projectImports(files);

  /** An import that leads nowhere. Angular's files reach esbuild compiled, where their lines are others. */
  const unresolved = (text: string, importer: string, spec: string): esbuild.OnResolveResult => {
    const lines = angular ? files[importer]?.split('\n') : undefined;
    const line = lines?.findIndex((l) => l.includes(`'${spec}'`) || l.includes(`"${spec}"`)) ?? -1;
    const location = lines && line >= 0 ? { file: importer, line: line + 1, column: lines[line].indexOf(spec), lineText: lines[line] } : undefined;
    return { errors: [{ text, location }] };
  };

  /** A package import, from the site ('' owner, `file` of it) or from another package. */
  const bare = (spec: string, importer: string, file = ''): esbuild.OnResolveResult => {
    if (!locked) return { path: unlockedUrl(spec, versions), namespace: 'http' };
    const name = basePackage(spec);
    const owner = owners.get(importer) ?? '';
    const at = lockPathOf(locked, name, owner);
    if (at) {
      const url = lockedUrl(spec, locked[at]);
      if (!owners.has(url)) owners.set(url, at);
      return { path: url, namespace: 'http' };
    }
    // An optional peer nobody installed: the package copes without it, as it does once published.
    if (owner) return { path: spec, namespace: 'absent' };
    return unresolved(`${name} is not installed: add it in the Packages view, or to package.json and package-lock.json.`, file, spec);
  };

  return {
    name: 'dcms-vfs',
    setup(build) {
      // CSS imported from JS is a no-op in the JS graph: esbuild-wasm has no
      // Tailwind/PostCSS pipeline, so the project's styles are collected and
      // compiled separately (see collectCss + the preview shell). This also
      // avoids esbuild's "import CSS into JS needs an output path" for the
      // multi-output (js+css) case.
      // A package's own stylesheet is not known by its name ('swiper/css'): see the http onLoad.
      build.onResolve({ filter: /^[./].*\.css$/ }, (args) => ({ path: args.path, namespace: 'cssnoop' }));
      build.onLoad({ filter: /.*/, namespace: 'cssnoop' }, () => ({ contents: '', loader: 'js' }));

      // Entry + relative imports from a local file stay in the vfs namespace.
      build.onResolve({ filter: /.*/ }, (args) => {
        if (args.path === NG_ENTRY && args.kind === 'entry-point') return { path: NG_ENTRY, namespace: 'ng-entry' };
        // The entry names project files from the project's root.
        if (args.namespace === 'ng-entry' && files[args.path] != null) return { path: args.path, namespace: 'vfs' };
        if (args.kind === 'entry-point') {
          return { path: args.path.replace(/^\/+/, ''), namespace: 'vfs' };
        }
        // Relative import from a local file.
        if (
          args.namespace === 'vfs' &&
          (args.path.startsWith('./') || args.path.startsWith('../'))
        ) {
          const resolved = ownFile(args.importer, args.path);
          if (resolved) return { path: resolved, namespace: 'vfs' };
          return unresolved(`Cannot resolve ${args.path} from ${args.importer}`, args.importer, args.path);
        }
        const own = args.namespace === 'vfs' ? ownFile(args.importer, args.path) : null;
        if (own) return { path: own, namespace: own.endsWith('.css') ? 'cssnoop' : 'vfs' };
        // Relative or absolute-path import from a CDN module. esm.sh emits
        // absolute paths (e.g. "/react@19.2.7/es2022/react.mjs") between its own
        // modules — resolve them against the importer's origin, not as bare specs.
        if (
          args.namespace === 'http' &&
          (args.path.startsWith('./') || args.path.startsWith('../') || args.path.startsWith('/'))
        ) {
          const url = new URL(args.path, args.importer);
          const owner = owners.get(args.importer);
          if (owner !== undefined && !owners.has(url.href)) owners.set(url.href, owner);
          const node = NODE_MODULE.exec(url.pathname)?.[1];
          const from = owner?.slice(owner.lastIndexOf('node_modules/') + 'node_modules/'.length) ?? args.importer;
          if (node && !new URL(args.importer).pathname.startsWith('/node/') && !nodeWarned.has(`${from} ${node}`)) {
            nodeWarned.add(`${from} ${node}`);
            return {
              path: url.href,
              namespace: 'http',
              warnings: [{ text: `${from} uses Node's "${node}", which browsers do not have. The preview substitutes it; the published site will not.` }],
            };
          }
          return { path: url.href, namespace: 'http' };
        }
        // Absolute CDN URL (esm.sh emits these between packages).
        if (args.path.startsWith('http://') || args.path.startsWith('https://')) {
          return { path: args.path, namespace: 'http' };
        }
        // React Router -> memory-router shim so it resolves inside the iframe.
        if (args.path.startsWith(REAL) && (args.namespace === 'rr-shim' || args.namespace === 'ng-shim')) return bare(args.path.slice(REAL.length), '');
        if (ROUTER_PKGS.has(args.path)) {
          return { path: args.path, namespace: 'rr-shim' };
        }
        // Not for the packages: '-dynamic' is built on the other, and one start needs one address.
        if (angular && args.namespace === 'vfs' && NG_START.has(args.path)) return { path: args.path, namespace: 'ng-shim' };
        return bare(args.path, args.namespace === 'http' ? args.importer : '', args.importer);
      });

      // CommonJS, so that any name imported from it is simply undefined.
      build.onLoad({ filter: /.*/, namespace: 'absent' }, () => ({ contents: 'module.exports = {};', loader: 'js' }));

      // Re-export the real router, overriding the URL-history factories with the
      // memory equivalent pinned to "/". A local export shadows the same name
      // from `export *`, so everything else passes through unchanged.
      build.onLoad({ filter: /.*/, namespace: 'rr-shim' }, (args) => {
        const real = JSON.stringify(REAL + args.path);
        // The preview's address bar (previewBridge): the router starts where the preview was
        // (window.__dcmsPreviewPath, so a reload stays on the page), reports every move
        // (__dcmsPreviewNav) and takes the bar's back, forward and typed paths (__dcmsPreviewGo).
        const contents = `
          export * from ${real};
          import { createMemoryRouter as __mem, MemoryRouter as __MR, useLocation as __useLoc, useNavigate as __useNav } from ${real};
          import { createElement as __h, useEffect as __eff } from 'react';
          const __start = () => (typeof window !== 'undefined' && window.__dcmsPreviewPath) || '/';
          const __report = (l) => { try { window.__dcmsPreviewNav && window.__dcmsPreviewNav(l.pathname + l.search + l.hash); } catch (e) {} };
          export const createBrowserRouter = (routes, opts = {}) => {
            const r = __mem(routes, { ...opts, initialEntries: opts.initialEntries ?? [__start()] });
            window.__dcmsPreviewGo = (to) => r.navigate(to);
            r.subscribe((s) => __report(s.location));
            __report(r.state.location);
            return r;
          };
          export const createHashRouter = createBrowserRouter;
          function __Reporter() {
            const l = __useLoc();
            const n = __useNav();
            window.__dcmsPreviewGo = (to) => n(to);
            __eff(() => __report(l), [l]);
            return null;
          }
          export const BrowserRouter = ({ children, ...props }) =>
            __h(__MR, { ...props, initialEntries: [__start()] }, __h(__Reporter), children);
          export const HashRouter = BrowserRouter;
        `;
        return { contents, loader: 'js', resolveDir: '/' };
      });

      if (angular) {
        // The compiler first: packages are published half compiled, and finish while they load.
        const parts = ['@angular/compiler', ...angular.polyfills, angular.entry];
        const entry = parts.map((p) => `import ${JSON.stringify(p)};`).join('\n');
        build.onLoad({ filter: /.*/, namespace: 'ng-entry' }, () => ({ contents: entry, loader: 'js' }));
        build.onLoad({ filter: /.*/, namespace: 'ng-shim' }, (args) => ({ contents: angularStart(args.path), loader: 'js', resolveDir: '/' }));
      }

      build.onLoad({ filter: /.*/, namespace: 'vfs' }, (args) => {
        const contents = files[args.path];
        if (contents == null) return { errors: [{ text: `File not found: ${args.path}` }] };
        // Binary entries are base64 — hand esbuild the raw bytes so the dataurl
        // loader re-encodes them correctly (a base64 string would double-encode).
        if (isBinaryPath(args.path)) {
          return { contents: base64ToBytes(contents), loader: loaderFor(args.path) };
        }
        const loader = loaderFor(args.path);
        if (angular && (loader === 'ts' || loader === 'tsx')) {
          const compiled = angular.compiler.compile(args.path);
          return 'js' in compiled ? { contents: compiled.js, loader: 'js', resolveDir: '/' } : { errors: compiled.errors };
        }
        // Vite's import.meta.glob, which a Mode D entry reads its documents and components with.
        const code = loader === 'ts' || loader === 'tsx' || loader === 'js' || loader === 'jsx' ? expandImportGlobs(contents, args.path, Object.keys(files)) : contents;
        return { contents: code, loader, resolveDir: '/' };
      });

      build.onLoad({ filter: /.*/, namespace: 'http' }, async (args) => {
        const got = await cdn(args.path);
        if (!got.ok) return { errors: [{ text: `Fetch ${args.path} -> ${got.status}` }] };
        if (got.type.includes('text/css')) {
          styles.set(args.path, { url: got.url, css: got.text });
          return { contents: '', loader: 'js' };
        }
        if (got.type.includes('json')) return { contents: got.text, loader: 'json' };
        // A package's image or font: its address, as Vite gives.
        if (/^(image|font|audio|video)\//.test(got.type)) return { contents: `export default ${JSON.stringify(got.url)};`, loader: 'js' };
        return { contents: got.text, loader: 'js' };
      });
    },
  };
}

/**
 * Angular's platform with an address kept in memory, joined to the preview's address bar the way
 * the React Router shim is: a srcdoc page can change neither its URL nor its history.
 */
function angularStart(name: string): string {
  const real = JSON.stringify(REAL + name);
  const platform = name.endsWith('-dynamic') ? 'platformBrowserDynamic' : 'platformBrowser';
  const start = `
    import { ${platform} as __platform } from ${real};
    export const ${platform} = (extra = []) => __platform([...extra, ...__providers]);
    ${
      name.endsWith('-dynamic')
        ? ''
        : `import { bootstrapApplication as __start } from ${real};
    export const bootstrapApplication = (root, options, context) =>
      __start(root, { ...options, providers: [...(options?.providers ?? []), ...__providers] }, context);`
    }`;
  return `
    export * from ${real};
    import { APP_BASE_HREF, PlatformLocation } from '@angular/common';
    class PreviewLocation extends PlatformLocation {
      entries = [{ url: new URL(window.__dcmsPreviewPath || '/', 'https://preview.invalid'), state: null }];
      at = 0;
      listeners = new Set();
      get url() { return this.entries[this.at].url; }
      get href() { return this.url.href; }
      get protocol() { return this.url.protocol; }
      get hostname() { return this.url.hostname; }
      get port() { return this.url.port; }
      get pathname() { return this.url.pathname; }
      get search() { return this.url.search; }
      get hash() { return this.url.hash; }
      getBaseHrefFromDOM() { return '/'; }
      getState() { return this.entries[this.at].state; }
      onPopState(fn) { this.listeners.add(fn); return () => this.listeners.delete(fn); }
      onHashChange() { return () => {}; }
      report() { try { window.__dcmsPreviewNav && window.__dcmsPreviewNav(this.pathname + this.search + this.hash); } catch (e) {} }
      push(state, url) { this.entries.splice(this.at + 1, Infinity, { url: new URL(url, this.href), state }); }
      pushState(state, title, url) {
        this.push(state, url);
        this.at++;
        this.report();
      }
      replaceState(state, title, url) {
        this.entries[this.at] = { url: new URL(url, this.href), state };
        this.report();
      }
      historyGo(by = 0) {
        const to = Math.min(this.entries.length - 1, Math.max(0, this.at + by));
        if (to === this.at) return;
        this.at = to;
        this.report();
        this.listeners.forEach((fn) => fn({ type: 'popstate', state: this.getState() }));
      }
      forward() { this.historyGo(1); }
      back() { this.historyGo(-1); }
    }
    const __location = new PreviewLocation();
    __location.report();
    window.__dcmsPreviewGo = (to) => {
      if (typeof to === 'number') return __location.historyGo(to);
      __location.push(null, to);
      __location.historyGo(1);
    };
    const __providers = [{ provide: PlatformLocation, useValue: __location }, { provide: APP_BASE_HREF, useValue: '/' }];
    ${start}
  `;
}

/** Resolve a relative import against the vfs, trying common extensions/index files. */
export function resolveRelative(
  importer: string,
  spec: string,
  files: Record<string, string>,
): string | null {
  const dir = importer.includes('/') ? importer.slice(0, importer.lastIndexOf('/')) : '';
  const segments = (dir ? `${dir}/${spec}` : spec).split('/');
  const stack: string[] = [];
  for (const seg of segments) {
    if (seg === '.' || seg === '') continue;
    if (seg === '..') stack.pop();
    else stack.push(seg);
  }
  const guess = stack.join('/');
  const candidates = [
    guess,
    `${guess}.ts`,
    `${guess}.tsx`,
    `${guess}.js`,
    `${guess}.jsx`,
    `${guess}.json`,
    `${guess}.css`,
    `${guess}/index.ts`,
    `${guess}/index.tsx`,
    `${guess}/index.js`,
  ];
  return candidates.find((c) => files[c] != null) ?? null;
}

/** The first tsconfig with `paths` or a `baseUrl`, which may have comments and trailing commas. */
function aliasesOf(files: Record<string, string>): { base?: string; paths: Record<string, string[]> } {
  for (const name of ['tsconfig.json', 'tsconfig.app.json']) {
    const text = (files[name] ?? '').replace(/("(?:\\.|[^"\\])*")|\/\*[\s\S]*?\*\/|\/\/.*/g, '$1').replace(/("(?:\\.|[^"\\])*")|,(?=\s*[}\]])/g, '$1');
    try {
      const { baseUrl, paths } = (JSON.parse(text) as { compilerOptions?: { baseUrl?: string; paths?: Record<string, string[]> } }).compilerOptions ?? {};
      if (baseUrl !== undefined || paths) return { base: baseUrl, paths: paths ?? {} };
    } catch {
      // Half-typed, or not there: the editor says so.
    }
  }
  return { paths: {} };
}

/** Finds the project file an import means: a relative one, or one of tsconfig's `paths` (`@app/x`). */
export function projectImports(files: Record<string, string>): (importer: string, spec: string) => string | null {
  const { base, paths } = aliasesOf(files);
  // As TypeScript: the name itself first, then the longest beginning that fits.
  const patterns = Object.keys(paths).sort((a, b) => Number(a.includes('*')) - Number(b.includes('*')) || b.indexOf('*') - a.indexOf('*'));
  return (importer, spec) => {
    if (/^\.{1,2}\//.test(spec)) return resolveRelative(importer, spec, files);
    for (const pattern of patterns) {
      const [start, end] = pattern.split('*');
      const fits = end === undefined ? spec === pattern : spec.length >= start.length + end.length && spec.startsWith(start) && spec.endsWith(end);
      if (!fits) continue;
      const rest = end === undefined ? '' : spec.slice(start.length, spec.length - end.length);
      for (const target of paths[pattern]) {
        const found = resolveRelative('', `${base ?? '.'}/${target.replace('*', () => rest)}`, files);
        if (found) return found;
      }
      return null;
    }
    return base === undefined ? null : resolveRelative('', `${base}/${spec}`, files);
  };
}

// Side-effect CSS imports in JS/TS ("import './styles/index.css'").
const SIDE_EFFECT_IMPORT_RE = /import\s+["']([^"']+)["'];?/g;
// CSS @import (bare, relative, or url()).
const AT_IMPORT_RE = /@import\s+(?:url\()?["']([^"']+)["']\)?[^;]*;/g;
// Tailwind v4 @source globs reference the filesystem; the browser engine scans
// the live DOM instead, so they are dropped from the preview stylesheet.
const AT_SOURCE_RE = /@source\b[^;]*;/g;
// url(...) references in CSS — rewritten to data URIs so relative assets
// (fonts, background images) resolve inside the srcdoc iframe.
const CSS_URL_RE = /url\(\s*(['"]?)([^'")]+)\1\s*\)/g;

/** Inline relative url() assets from a stylesheet as data URIs (fonts, images). */
function rewriteCssUrls(css: string, cssPath: string, files: Record<string, string>): string {
  return css.replace(CSS_URL_RE, (full, _quote: string, spec: string) => {
    if (!spec.startsWith('./') && !spec.startsWith('../')) return full; // leave remote/data/absolute
    const clean = spec.split(/[?#]/)[0]; // drop cache-busting query/fragment
    const resolved = resolveRelative(cssPath, clean, files);
    if (!resolved || files[resolved] == null) return full;
    const base64 = isBinaryPath(resolved)
      ? files[resolved]
      : bytesToBase64(new TextEncoder().encode(files[resolved]));
    return `url("data:${mimeOf(resolved)};base64,${base64}")`;
  });
}

/** Order JS files so the entry (main.*) is scanned first, then shallowest paths. */
function cssScanRank(path: string): number {
  if (/(^|\/)main\.[jt]sx?$/.test(path)) return 0;
  return 1 + path.split('/').length;
}

/** A package's stylesheet with its own imports inlined and its url()s made absolute: it is read from a srcdoc page. */
async function packageCss(sheet: { url: string; css: string }, seen: Set<string>): Promise<string> {
  if (seen.has(sheet.url)) return '';
  seen.add(sheet.url);
  let out = '';
  let last = 0;
  for (const m of sheet.css.matchAll(AT_IMPORT_RE)) {
    out += sheet.css.slice(last, m.index);
    last = m.index + m[0].length;
    const url = new URL(m[1], sheet.url).href;
    if (!seen.has(url)) out += await packageCss(await fetchCss(url), seen);
  }
  out += sheet.css.slice(last);
  return out.replace(CSS_URL_RE, (full, _quote: string, spec: string) =>
    /^(data:|https?:|#|blob:)/.test(spec) ? full : `url("${new URL(spec, sheet.url).href}")`,
  );
}

async function fetchCss(url: string): Promise<{ url: string; css: string }> {
  const got = await cdn(url);
  if (!got.ok) throw new Error(`Fetch ${url} -> ${got.status}`);
  if (!got.type.includes('text/css')) throw new Error(`${url} is not a stylesheet.`);
  return { url: got.url, css: got.text };
}

/** Reads the project's stylesheets, each once, with their `@import`s inlined and their files as data URIs. */
export function stylesheets(files: Record<string, string>, versions: Record<string, string>) {
  const locked = lockedPackages(files);
  const urlOf = (spec: string) => {
    if (/^https?:/.test(spec)) return spec;
    const at = locked && lockPathOf(locked, basePackage(spec), '');
    return at ? lockedUrl(spec, locked[at]) : unlockedUrl(spec, versions);
  };
  const seen = new Set<string>();
  const found = { usesTailwind: false };

  const inline = async (path: string): Promise<string> => {
    if (seen.has(path)) return '';
    seen.add(path);
    const raw = files[path] ?? '';
    let css = '';
    let last = 0;
    for (const m of raw.matchAll(AT_IMPORT_RE)) {
      const spec = m[1];
      css += raw.slice(last, m.index);
      last = m.index + m[0].length;
      if (/^tailwindcss(\/|$)/.test(spec)) {
        found.usesTailwind = true;
        css += `@import "${spec}";`; // strip source(none)/media so the engine scans the DOM
      } else if (spec.startsWith('./') || spec.startsWith('../')) {
        const resolved = resolveRelative(path, spec, files);
        if (resolved) css += await inline(resolved);
      } else if (/^(https?:)?\/\//.test(spec)) {
        css += m[0]; // a font service's address: the browser's to load
      } else {
        css += await packageCss(await fetchCss(urlOf(spec)), seen);
      }
    }
    css = (css + raw.slice(last)).replace(AT_SOURCE_RE, '');
    css = rewriteCssUrls(css, path, files);
    if (/@tailwind\b/.test(css)) found.usesTailwind = true;
    return `${css}\n`;
  };

  return { inline, urlOf, seen, found };
}

/**
 * Gather the page's stylesheet for the preview. esbuild does not touch CSS, so here we walk every
 * side-effect import from the JS graph in order: the project's own stylesheets, with their
 * `@import` chain inlined, and the packages' the bundling came across. A bare
 * `@import 'tailwindcss'` stays for the in-browser Tailwind engine (dropping its `source(none)`
 * and `@source` directives so it auto-scans the DOM); whether it is in play is reported.
 */
export async function collectCss(
  files: Record<string, string>,
  versions: Record<string, string>,
  styles: PackageStyles,
  /** Stylesheets no module imports: those angular.json names. */
  roots: readonly string[] = [],
): Promise<{ css: string; usesTailwind: boolean }> {
  const jsRe = /\.(tsx?|jsx?|mjs|cjs)$/;
  const { inline, urlOf, seen, found } = stylesheets(files, versions);
  const ownFile = projectImports(files);

  let out = '';
  for (const root of roots) {
    const path = root.replace(/^\.\//, '');
    // As in angular.json: a file from the project's root, or a package's stylesheet.
    out += files[path] != null ? await inline(path) : await packageCss(await fetchCss(urlOf(path.replace(/^node_modules\//, ''))), seen);
  }
  const jsFiles = Object.keys(files)
    .filter((p) => jsRe.test(p))
    .sort((a, b) => cssScanRank(a) - cssScanRank(b));
  for (const js of jsFiles) {
    for (const m of files[js].matchAll(SIDE_EFFECT_IMPORT_RE)) {
      const spec = m[1];
      const own = ownFile(js, spec);
      if (own?.endsWith('.css')) out += await inline(own);
      if (own || /^\.{1,2}\//.test(spec)) continue;
      const sheet = styles.get(urlOf(spec));
      if (sheet) out += await packageCss(sheet, seen);
    }
  }
  return { css: out.trim(), usesTailwind: found.usesTailwind };
}
