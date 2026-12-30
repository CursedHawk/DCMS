import { describe, expect, it, vi } from 'vitest';

// The rules below need no editor.
vi.mock('../site-source', () => ({}));
vi.mock('./types/paletteLibs', () => ({}));
const { codeDirOf, codeFileOf, definitionIn, loadedBy, placeOf } = await import('./library');

describe('placeOf', () => {
  it('finds the innermost package a path belongs to', () => {
    expect(placeOf('node_modules/@mui/material/Button/Button.d.ts')).toEqual({ dir: 'node_modules/@mui/material', name: '@mui/material', file: 'Button/Button.d.ts' });
    expect(placeOf('node_modules/a/node_modules/b/index.js')).toEqual({ dir: 'node_modules/a/node_modules/b', name: 'b', file: 'index.js' });
    expect(placeOf('lib.dom.d.ts')).toBeNull();
  });
});

describe('codeDirOf', () => {
  it.each([
    ['node_modules/@types/react', 'node_modules/react'],
    ['node_modules/@types/scope__name', 'node_modules/@scope/name'],
    ['node_modules/a/node_modules/@types/b', 'node_modules/a/node_modules/b'],
    ['node_modules/@mui/material', 'node_modules/@mui/material'],
  ])('%s', (types, code) => expect(codeDirOf(types)).toBe(code));
});

describe('codeFileOf', () => {
  it.each([
    ['the script beside it', 'dist/index.d.mts', ['dist/index.cjs', 'dist/index.d.mts', 'dist/index.mjs'], 'dist/index.mjs', 'dist/index.mjs'],
    ['the same path in another folder, as an import loads it', 'types/chart/LineChart.d.ts', ['es6/chart/LineChart.js', 'lib/chart/LineChart.js', 'umd/Recharts.js'], 'es6/index.js', 'es6/chart/LineChart.js'],
    ['not just any index', 'types/a/index.d.ts', ['dist/b/index.js', 'dist/main.js'], 'dist/main.js', 'dist/main.js'],
    ['what an import runs, when nothing is named alike', 'types.d.ts', ['dist/main.js'], 'dist/main.js', 'dist/main.js'],
    ['nothing, for a package of types only', 'index.d.ts', ['index.d.ts'], null, null],
    ['nothing, for a file that is code already', 'index.js', ['index.js'], 'index.js', null],
  ])('%s', (_, declaration, files, entry, code) => expect(codeFileOf(declaration, files, entry)).toBe(code));
});

describe('definitionIn', () => {
  it.each([
    ['a function rather than its uses', 'run(useState); function useState(a) {}', 'useState', 'function useState'],
    ['a CommonJS export', 'var a = useMemo2; exports.useMemo = function () {};', 'useMemo', 'exports.useMemo'],
    ['a name with a dollar', 'const $a$b = 1; const $a = 2;', '$a', 'const $a ='],
  ])('%s', (_, text, name, around) => expect(definitionIn(text, name)).toBe(text.indexOf(around) + around.indexOf(name)));
  it('is nowhere in a file that only passes the name on', () => expect(definitionIn("export { cn } from './cn.js';", 'cn')).toBeNull());
});

describe('loadedBy', () => {
  it('lists the files of the package a script loads, a readable build first', () => {
    const text = "if (x) { module.exports = require('./cjs/a.production.js'); } else { module.exports = require('./cjs/a.development'); } export * from '../up/b.mjs'; import 'react'; import('./gone.js');";
    expect(loadedBy('lib/index.js', text, new Set(['lib/cjs/a.production.js', 'lib/cjs/a.development.js', 'up/b.mjs']))).toEqual(['lib/cjs/a.development.js', 'lib/cjs/a.production.js', 'up/b.mjs']);
  });
});
