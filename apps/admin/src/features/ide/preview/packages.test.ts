import * as esbuild from 'esbuild-wasm';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { lockPathOf, siteVersions, untyped } from './packages';
import { angularCompiler } from './angular';
import { collectCss, NG_ENTRY, projectImports, vfsPlugin, type PackageStyles } from './vfsPlugin';

// esbuild insists that TextEncoder makes this realm's Uint8Array, which jsdom's does not.
vi.hoisted(() => {
  globalThis.Uint8Array = new TextEncoder().encode('').constructor as Uint8ArrayConstructor;
});

const json = (v: unknown) => JSON.stringify(v);

describe('package versions', () => {
  it('finds a dependency from the package that imports it, as Node does', () => {
    const locked = { 'node_modules/a': '1.0.0', 'node_modules/b': '2.0.0', 'node_modules/a/node_modules/b': '1.0.0', 'node_modules/@s/c': '3.0.0' };
    expect(lockPathOf(locked, 'b', '')).toBe('node_modules/b');
    expect(lockPathOf(locked, 'b', 'node_modules/a')).toBe('node_modules/a/node_modules/b');
    expect(lockPathOf(locked, '@s/c', 'node_modules/a/node_modules/b')).toBe('node_modules/@s/c');
    expect(lockPathOf(locked, 'nope', 'node_modules/@s/c')).toBeNull();
  });

  it("prefers the site's own version to the palette's", () => {
    const files = { 'package.json': json({ dependencies: { react: '19.1.0', recharts: '^3.0.0', odd: 'npm:x@1' } }) };
    expect(siteVersions(files, { react: '19.2.7', zod: '4.0.0' })).toEqual({ react: '19.1.0', recharts: '^3.0.0', zod: '4.0.0' });
  });
});

describe('the names tsconfig.json gives folders', () => {
  const files = {
    'tsconfig.json': '/* As the CLI writes it. */ { "compilerOptions": { "baseUrl": "./", // here\n "paths": { "@app/*": ["src/app/*"], "@app/env": ["src/env.dev.ts"], "~": ["src/index.ts"], }, }, }',
    'src/app/a/card.ts': '',
    'src/env.dev.ts': '',
    'src/index.ts': '',
    'src/theme.css': '',
  };

  it('finds the file, the most exact name first', () => {
    const find = projectImports(files);
    expect(['@app/a/card', '@app/env', '~', './card', 'src/theme.css', '@app/none', 'rxjs', '@angular/core'].map((spec) => find('src/app/a/x.ts', spec))).toEqual([
      'src/app/a/card.ts', 'src/env.dev.ts', 'src/index.ts', 'src/app/a/card.ts', 'src/theme.css', null, null, null,
    ]);
  });

  it('works without a baseUrl, and leaves packages alone without any names', () => {
    expect(projectImports({ ...files, 'tsconfig.json': '{ "compilerOptions": { "paths": { "@/*": ["./src/*"] } } }' })('src/x.ts', '@/theme.css')).toBe('src/theme.css');
    expect(projectImports({ 'src/x.ts': '', 'react.ts': '' })('src/x.ts', 'react')).toBeNull();
    expect(projectImports({ ...files, 'tsconfig.json': '{ "compilerOptions": {' })('src/x.ts', '@app/env')).toBeNull();
  });
});

describe('bundling packages', () => {
  afterEach(() => vi.unstubAllGlobals());

  let requests: (RequestInit | undefined)[] = [];

  async function bundle(source: string, cdn: Record<string, [type: string, body: string]>, extra: Record<string, string> = {}) {
    requests = [];
    vi.stubGlobal('fetch', async (url: string, init?: RequestInit) => {
      requests.push(init);
      const hit = cdn[url.replace('https://esm.sh', '')];
      return new Response(hit?.[1] ?? '', { status: hit ? 200 : 404, headers: { 'content-type': hit?.[0] ?? 'text/plain' } });
    });
    const files = { 'src/main.tsx': source, ...extra };
    const styles: PackageStyles = new Map();
    try {
      const built = await esbuild.build({ entryPoints: ['/src/main.tsx'], bundle: true, write: false, format: 'esm', logLevel: 'silent', plugins: [vfsPlugin(files, {}, styles)] });
      return { js: built.outputFiles[0].text, warnings: built.warnings.map((w) => w.text), errors: [], ...(await collectCss(files, {}, styles)) };
    } catch (e) {
      return { js: '', css: '', warnings: [], errors: (e as esbuild.BuildFailure).errors.map((x) => x.text) };
    }
  }

  const lock = json({
    packages: {
      '': {},
      'node_modules/one': { version: '1.0.0' },
      'node_modules/shared': { version: '2.0.0' },
      'node_modules/one/node_modules/shared': { version: '1.5.0' },
    },
  });
  const js = 'application/javascript';

  it('starts Angular with its compiler, and places what is wrong in the file as it is written', async () => {
    const served: Record<string, string> = {
      '/*@angular/core@21.0.0': 'export const Component = () => (c) => c;',
      '/*@angular/common@21.0.0': 'export const APP_BASE_HREF = 1; export class PlatformLocation {}',
      '/*@angular/compiler@21.0.0': 'console.log("compiler");',
      '/*@angular/platform-browser@21.0.0': 'export const bootstrapApplication = () => {}; export const platformBrowser = () => {}; export const other = 1;',
    };
    vi.stubGlobal('fetch', async (url: string) => {
      const body = served[url.replace('https://esm.sh', '')];
      return new Response(body ?? '', { status: body ? 200 : 404, headers: { 'content-type': js } });
    });
    const packages = Object.fromEntries(['core', 'common', 'compiler', 'platform-browser'].map((n) => [`node_modules/@angular/${n}`, { version: '21.0.0' }]));
    const build = async (main: string) => {
      const files = { 'src/main.ts': main, 'package-lock.json': json({ packages: { '': {}, ...packages } }) };
      const compiler = await angularCompiler(files, projectImports(files), async () => '');
      return esbuild.build({ entryPoints: [NG_ENTRY], bundle: true, write: false, format: 'esm', logLevel: 'silent', plugins: [vfsPlugin(files, {}, new Map(), { compiler, entry: 'src/main.ts', polyfills: [] })] });
    };
    const main = "import { Component } from '@angular/core';\nimport { bootstrapApplication } from '@angular/platform-browser';\n// A line that is not in the compiled file.\ninterface Gone {}\n@Component({ template: 'x' })\nclass App {}\nbootstrapApplication(App);\nconsole.log('main');\n";
    const text = (await build(main)).outputFiles[0].text;
    // The entry has no exports, so esbuild makes it a function: what counts is when that is called.
    expect(text.indexOf('"compiler"')).toBeLessThan(text.lastIndexOf('require_main()'));
    expect(text).toContain('extends PlatformLocation');

    const failed = await build(`${main}import { x } from './nowhere';\nimport { y } from 'nothing';\nconsole.log(x, y);\n`).then(() => null, (e: esbuild.BuildFailure) => e.errors.map((m) => `${m.location?.line}: ${m.text}`));
    expect(failed).toEqual([expect.stringContaining('9: Cannot resolve ./nowhere'), expect.stringContaining('10: nothing is not installed')]);
  });

  it('follows the lock into nested versions, and says what is not installed', async () => {
    const files = { 'package-lock.json': lock };
    const ok = await bundle(
      "import 'one'; import shared from 'shared'; console.log(shared);",
      {
        '/*one@1.0.0': [js, 'export * from "/*one@1.0.0/es2022/one.mjs";'],
        '/*one@1.0.0/es2022/one.mjs': [js, 'import s from "shared"; import { extra } from "optional-peer"; import "/node/fs.mjs"; console.log("nested " + s, extra);'],
        '/*shared@1.5.0': [js, 'export default "one-five";'],
        '/*shared@2.0.0': [js, 'export default "two-zero";'],
        '/node/fs.mjs': [js, 'export default {};'],
      },
      files,
    );
    expect(ok.errors).toEqual([]);
    expect(ok.js).toContain('one-five');
    expect(ok.js).toContain('two-zero');
    expect(ok.warnings).toEqual([expect.stringContaining('one uses Node\'s "fs"')]);

    const missing = await bundle("import 'three';", {}, files);
    expect(missing.errors).toEqual([expect.stringContaining('three is not installed')]);
  });

  it("never hands a site what the console's own addresses answer", async () => {
    const own = `${location.origin}/api/admin/secrets`;
    const { errors } = await bundle(`import data from '${own}'; console.log(data);`, { [own]: ['application/json', '{"secret":1}'] });
    expect(errors).toEqual([expect.stringContaining("console's own address")]);
    expect(requests).toEqual([expect.objectContaining({ credentials: 'omit' })]);
  });

  it("brings the packages' stylesheets, whatever their import is called", async () => {
    const { css, errors } = await bundle(
      "import './site.css'; import 'one/css';",
      {
        '/*one@1.0.0/css': ['text/css', '@import "./base.css"; .one { background: url(img/a.png) }'],
        '/*one@1.0.0/base.css': ['text/css', '.base { color: red }'],
        '/*shared@2.0.0/dist/s.css': ['text/css', '.shared { color: blue }'],
      },
      { 'package-lock.json': lock, 'src/site.css': '@import "shared/dist/s.css"; @import url("https://fonts.example/x.css"); .site { color: green }' },
    );
    expect(errors).toEqual([]);
    expect(css).toMatch(/\.shared[\s\S]*fonts\.example[\s\S]*\.site[\s\S]*\.base[\s\S]*\.one/);
    expect(css).toContain('url("https://esm.sh/*one@1.0.0/img/a.png")');
  });
});

describe('package types', () => {
  it('leaves no stub over a package that has declarations', () => {
    const files = {
      'package.json': json({ dependencies: { react: '1', typed: '1', bare: '1', '@s/by-types': '1' }, devDependencies: { vite: '6', '@types/s__by-types': '1' } }),
      'package-lock.json': '{}',
    };
    const types = { 'node_modules/typed/index.d.mts': '', 'node_modules/bare/package.json': '{}', 'node_modules/@types/s__by-types/index.d.ts': '' };
    expect(untyped(files, types, ['zod'])).toEqual(['bare', 'vite']);
    expect(untyped({ 'package.json': files['package.json'] }, {}, ['zod'])).toContain('zod');
  });
});
