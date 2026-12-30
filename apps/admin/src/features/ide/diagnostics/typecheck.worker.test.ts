import { describe, expect, it, vi } from 'vitest';
import type { TypeCheckRequest, TypeCheckResponse } from './typecheck.worker';

/**
 * The agent run's own type checker (ADR 0033), driven in-process.
 *
 * <p>The two codes are the ones the HrSite run left behind when it lost track of App.tsx: a
 * duplicated component (TS2393) and a reference to one it had deleted (TS2304). Monaco's checker
 * reported neither for a run whose editor was not on screen.</p>
 */
describe('typecheck worker', () => {
  it('reports what the HrSite run broke, and nothing for a clean file', async () => {
    const posted: TypeCheckResponse[] = [];
    vi.spyOn(self, 'postMessage').mockImplementation((message: unknown) => {
      posted.push(message as TypeCheckResponse);
    });
    await import('./typecheck.worker');

    const request: TypeCheckRequest = {
      id: 1,
      files: {
        'src/App.ts': 'function WorkHub() {}\nfunction WorkHub() {}\nexport const page = Records;\n',
        'src/ok.ts': 'export const answer: number = 42;\n',
      },
      paths: ['src/App.ts', 'src/ok.ts'],
      extraLibs: [],
    };
    (self.onmessage as (event: MessageEvent<TypeCheckRequest>) => void)({ data: request } as MessageEvent<TypeCheckRequest>);

    const response = posted.find((m) => m.id === 1);
    expect(response?.error).toBeUndefined();
    const codes = (response?.diagnostics?.['src/App.ts'] ?? []).map((d) => d.code);
    expect(codes).toEqual(expect.arrayContaining([2393, 2304]));
    expect(response?.diagnostics?.['src/ok.ts']).toEqual([]);
  }, 60_000);

  it('says what the site\'s own compiler would: its tsconfig, every kind of file, packages without types', async () => {
    const posted: TypeCheckResponse[] = [];
    vi.spyOn(self, 'postMessage').mockImplementation((message: unknown) => {
      posted.push(message as TypeCheckResponse);
    });
    await import('./typecheck.worker');
    const files: Record<string, string> = {
      // Comments and trailing commas are allowed here.
      'tsconfig.json': '{\n  // aliases\n  "compilerOptions": { "strict": true, "jsx": "preserve", "module": "esnext", "verbatimModuleSyntax": true, "erasableSyntaxOnly": true, "noUncheckedSideEffectImports": true, "noUnusedLocals": true, "paths": { "@/*": ["./src/*"] }, },\n  "include": ["src"],\n}',
      'src/data.json': '{ "items": [{ "name": "a" }] }',
      'src/util.js': 'export function twice(n) { return n * 2; }',
      'src/site.ts': 'export const site = { name: "x" };\nexport interface Named { name: string }',
      'src/good.ts': [
        "import data from './data.json';",
        "import { twice } from './util';",
        "import { site, Named } from '@/site';",
        "import 'typed/css';",
        'enum Size { Small }',
        'const unused: Named = site;',
        "import { other } from '~/elsewhere';",
        "import lib, { make } from 'untyped';",
        "import icon from 'typed/dist/icon.js';",
        'const maybe: (string | null)[] = [];',
        'export const names = data.items.map((i) => i.name.toUpperCase());',
        // TypeScript 5.5 infers the predicate.
        'export const upper = maybe.filter((x) => x !== null).map((x) => x.toUpperCase());',
        'export const made = make<string>((set) => set(lib));',
        'export type Made = lib.Thing;',
        'export const n: number = twice(site.name.length);',
        'export { other, icon };',
      ].join('\n'),
      'src/bad.ts': [
        "import data from './data.json';",
        "import { site } from '@/site';",
        "import { gone } from 'not-installed';",
        "import { nope } from './nope';",
        "import fs from 'node:fs';",
        'export const a: number = site.name;',
        'export const b = data.missing;',
        'export const c = (x) => x;',
        'export { gone, nope, fs };',
      ].join('\n'),
      'vite.config.ts': "import path from 'node:path';\nexport default { root: path.resolve(__dirname, process.cwd()) };\n",
    };
    const request: TypeCheckRequest = {
      id: 2,
      files,
      paths: ['src/good.ts', 'src/bad.ts', 'vite.config.ts'],
      extraLibs: [
        { path: 'file:///node_modules/@dcms-ambient/index.d.ts', content: "declare module 'untyped';" },
        { path: 'file:///node_modules/typed/index.d.ts', content: 'export declare const t: string;' },
      ],
    };
    (self.onmessage as (event: MessageEvent<TypeCheckRequest>) => void)({ data: request } as MessageEvent<TypeCheckRequest>);

    const response = posted.find((m) => m.id === 2);
    expect(response?.error).toBeUndefined();
    expect(response?.diagnostics?.['src/good.ts']).toEqual([]);
    expect(response?.diagnostics?.['vite.config.ts']).toEqual([]);
    expect(response?.diagnostics?.['src/bad.ts']?.map((d) => d.code)).toEqual([2307, 2307, 2307, 2322, 2339, 7006]);
  }, 60_000);

  it('sees a package added, and then updated, while the file importing it stays as it was', async () => {
    const posted: TypeCheckResponse[] = [];
    vi.spyOn(self, 'postMessage').mockImplementation((message: unknown) => {
      posted.push(message as TypeCheckResponse);
    });
    await import('./typecheck.worker');
    const codes = (id: number, types?: string) => {
      const data: TypeCheckRequest = {
        id,
        files: { 'src/a.ts': "import { charm } from 'typed-charm';\nexport const mine: string = charm;\n" },
        paths: ['src/a.ts'],
        extraLibs: types ? [{ path: 'file:///node_modules/typed-charm/index.d.ts', content: types }] : [],
      };
      (self.onmessage as (event: MessageEvent<TypeCheckRequest>) => void)({ data } as MessageEvent<TypeCheckRequest>);
      return posted.find((m) => m.id === id)?.diagnostics?.['src/a.ts'].map((d) => d.code);
    };
    expect(codes(11)).toEqual([2307]);
    expect(codes(12, 'export declare const charm: string;')).toEqual([]);
    expect(codes(13, 'export declare const charm: number;')).toEqual([2322]);
  }, 60_000);
});
