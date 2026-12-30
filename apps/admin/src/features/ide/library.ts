import type * as Monaco from 'monaco-editor';
import { api } from '../../lib/api';
import { languageOf, monaco, pathOfUri, uriOf, useVfs } from '../site-source';
import { dependenciesOf, lockedPackages } from './preview/packages';
import { AMBIENT_PATH } from './types/paletteLibs';

/**
 * Libraries, read-only (ADR 0051): go to definition lands in a package's declarations, which the
 * type checker already holds, and from there its published code is fetched a file at a time. A
 * library's file is a Monaco model and a tab, never a file of the project, so nothing saves it.
 */

interface PackageSource {
  name: string;
  version: string;
  /** The file an import of the package runs. */
  entry: string | null;
  files: string[];
  text: string | null;
}

export interface LibraryPlace {
  /** Where the package is installed: `node_modules/@types/react`. */
  dir: string;
  name: string;
  /** The path inside it. */
  file: string;
}

/** Which package a path belongs to; null for a file of no package (TypeScript's own, the generated SDK). */
export function placeOf(path: string): LibraryPlace | null {
  const match = /^((?:.*\/)?node_modules\/((?:@[^/]+\/)?[^/]+))\/(.+)$/.exec(path);
  return match && { dir: match[1], name: match[2], file: match[3] };
}

/** Where the code that `dir`'s declarations describe is installed: `@types/scope__name` is about `@scope/name`. */
export const codeDirOf = (dir: string): string => dir.replace(/@types\/(?:([^/]+?)__)?([^/]+)$/, (_, scope?: string, name?: string) => (scope ? `@${scope}/${name}` : name!));

/** The code behind a declaration file: the script of the same name nearest to it, else what an import runs. */
export function codeFileOf(declaration: string, files: readonly string[], entry: string | null): string | null {
  const stem = declaration.replace(/\.d\.([cm]?)ts$/, '');
  if (stem === declaration) return null;
  const wanted = stem.split('/');
  const twin = `.${/\.d\.([cm]?)ts$/.exec(declaration)![1]}js`;
  const root = entry?.split('/')[0];
  let best: { file: string; score: number } | undefined;
  for (const file of files) {
    if (!/\.[cm]?[jt]sx?$/.test(file) || /\.d\.[cm]?ts$/.test(file)) continue;
    const parts = file.replace(/\.[^./]+$/, '').split('/');
    let same = 0;
    while (same < parts.length && same < wanted.length && parts.at(-1 - same) === wanted.at(-1 - same)) same++;
    // `index` is in every folder: alone it says nothing.
    if (same === 0 || (same === 1 && wanted.length > 1 && wanted.at(-1) === 'index')) continue;
    // Beside it, then as an import would load it (`es6/` rather than `umd/`), then of its kind (`.mjs` for `.d.mts`).
    const score = same * 8 + (parts.length === same && wanted.length === same ? 4 : 0) + (file.split('/')[0] === root ? 2 : 0) + (file.endsWith(twin) ? 1 : 0);
    if (!best || score > best.score) best = { file, score };
  }
  return best?.file ?? entry;
}

/** Where `name` is defined in a script, as an offset; null when it only passes it on. */
export function definitionIn(text: string, name: string): number | null {
  const word = name.replace(/\$/g, '\\$');
  for (const pattern of [`\\b(?:function\\*?|class|const|let|var)\\s+(${word})(?![\\w$])`, `(?:exports|prototype)\\.(${word})\\s*=`]) {
    const match = new RegExp(pattern, 'd').exec(text);
    if (match) return match.indices![1][0];
  }
  return null;
}

/** The package's own files a script loads, as paths in the package: a development build before a minified one. */
export function loadedBy(file: string, text: string, files: ReadonlySet<string>): string[] {
  const found = new Set<string>();
  for (const [, specifier] of text.matchAll(/(?:\bfrom\s*|\bimport\s*\(?\s*|\brequire\s*\(\s*)['"](\.{1,2}\/[^'"]+)['"]/g)) {
    const path = new URL(specifier, `file:///${file}`).pathname.slice(1);
    const at = [path, `${path}.js`, `${path}/index.js`].find((p) => files.has(p));
    if (at) found.add(at);
  }
  return [...found].sort((x, y) => Number(y.includes('development')) - Number(x.includes('development')));
}

const isLibrary = (path: string) => /^(node_modules|\.dcms)\//.test(path) || /^lib\.[\w.]+\.d\.ts$/.test(path);
/** Whether an open tab is a library's rather than the project's. */
export const isLibraryTab = (path: string | null): path is string => path !== null && isLibrary(path) && useVfs.getState().files[path] === undefined;

const modelOf = (path: string) => monaco.editor.getModel(monaco.Uri.parse(uriOf(path)));
const declarations = () => monaco.languages.typescript.typescriptDefaults.getExtraLibs();

/** The version installed at `dir`, as far as the editor knows. */
export function versionAt(dir: string): string | undefined {
  const { files } = useVfs.getState();
  try {
    const { version } = JSON.parse(declarations()[uriOf(`${dir}/package.json`)]?.content ?? '{}') as { version?: string };
    if (version) return version;
  } catch {
    // The lock knows as well.
  }
  // Without either, the version npm would start from: `^19.0.0` is 19.0.0 or a little newer.
  return lockedPackages(files)?.[dir] ?? /^[\^~]?(\d+\.\d+\.\d+[-\w.]*)$/.exec(dependenciesOf(files, ['dependencies', 'devDependencies'])[placeOf(`${dir}/x`)!.name] ?? '')?.[1];
}

let packagesApi: string | undefined;
const lists = new Map<string, Promise<PackageSource>>();
/** The files fetched rather than held by the type checker, and the version each is of. */
const fetched = new Map<string, string>();

const ask = (name: string, version: string, file?: string) =>
  api.get<PackageSource>(`${packagesApi}/source?${new URLSearchParams({ name, version, ...(file ? { file } : {}) }).toString()}`);

/** The files of the package installed at `dir`. */
export function listPackage(dir: string): Promise<PackageSource> {
  const { name } = placeOf(`${dir}/x`)!;
  const version = versionAt(dir);
  if (!packagesApi || !version) return Promise.reject(new Error(`${name} is not an installed npm package.`));
  const key = `${name}@${version}`;
  const known = lists.get(key);
  if (known) return known;
  const list = ask(name, version);
  lists.set(key, list);
  list.catch(() => lists.delete(key));
  return list;
}

/** Where each library file was opened from, for the way back. */
const origins = new Map<string, { path: string; line: number; column: number }>();

function show(path: string, line = 1, column = 1): void {
  const { activePath, revealAt } = useVfs.getState();
  // A library's file keeps the way back it has, so two that refer to each other never lead in a circle.
  if (activePath && activePath !== path && (!isLibraryTab(activePath) || !origins.has(path))) {
    const from = editorOf(activePath)?.getPosition();
    origins.set(path, { path: activePath, line: from?.lineNumber ?? 1, column: from?.column ?? 1 });
  }
  revealAt(path, line, column);
}

export function goBack(path: string): void {
  const from = origins.get(path);
  origins.delete(path);
  useVfs.getState().closeTab(path);
  if (from && (modelOf(from.path) || useVfs.getState().files[from.path] !== undefined)) useVfs.getState().revealAt(from.path, from.line, from.column);
}

const editorOf = (path: string) => monaco.editor.getEditors().find((e) => e.getModel() === modelOf(path));

/** The model of one file of the package at `dir`, fetched unless the type checker holds it. */
async function load(dir: string, file: string): Promise<Monaco.editor.ITextModel> {
  const path = `${dir}/${file}`;
  const held = declarations()[uriOf(path)]?.content;
  const source = modelOf(path) || held !== undefined ? undefined : await ask(placeOf(path)!.name, versionAt(dir)!, file);
  const known = modelOf(path); // Also when asked for twice while the first was on its way.
  if (known) return known;
  if (source) fetched.set(path, source.version);
  return monaco.editor.createModel(held ?? source?.text ?? '', languageOf(path), monaco.Uri.parse(uriOf(path)));
}

/** Opens one file of the package at `dir`, at the definition of `name` or its first mention. */
export async function openPackageFile(dir: string, file: string, name?: string): Promise<void> {
  const model = await load(dir, file);
  const text = model.getValue();
  const at = model.getPositionAt(name ? (definitionIn(text, name) ?? Math.max(0, text.indexOf(name))) : 0);
  show(`${dir}/${file}`, at.lineNumber, at.column);
}

const KEYWORDS = new Set('import export default declare type interface namespace module function class const let var enum abstract from as'.split(' '));

/** The code behind the declaration file `path`, at the name under the cursor. False when the package publishes none. */
export async function openCode(path: string): Promise<boolean> {
  const { dir, file } = placeOf(path)!;
  const model = modelOf(path);
  const position = editorOf(path)?.getPosition();
  const word = model && position ? model.getWordAtPosition(position)?.word : undefined;
  // A package's name in an import leads to the top of its file, where the word is not a name.
  return openCodeIn(dir, file, word && KEYWORDS.has(word) ? undefined : word);
}

/** Where the code `dir` describes is installed: beside a nested @types, or where everything else is. */
export function codeAt(dir: string): string | undefined {
  const code = codeDirOf(dir);
  return [code, `node_modules/${placeOf(`${code}/x`)!.name}`].find((d) => versionAt(d));
}

async function openCodeIn(dir: string, declaration: string, name?: string): Promise<boolean> {
  const at = codeAt(dir) ?? codeDirOf(dir);
  const { files, entry } = await listPackage(at);
  const file = codeFileOf(declaration, files, entry);
  if (!file) return false;
  // A script that only passes the name on (React's index.js) is followed to where it is defined, a few files at most.
  let place = file;
  const all = new Set(files);
  const next = new Set([file]);
  let looked = 0;
  for (const candidate of name ? next : []) {
    if (++looked > 6) break;
    const text = (await load(at, candidate)).getValue();
    if (definitionIn(text, name!) !== null) {
      place = candidate;
      break;
    }
    for (const loaded of loadedBy(candidate, text, all)) next.add(loaded);
  }
  await openPackageFile(at, place, name);
  return true;
}

/** Until the returned function is called, go to definition also opens libraries. `source` is where their code is asked for. */
export function openLibraries(source: string | undefined, onError: (error: unknown) => void): () => void {
  packagesApi = source;
  const opener = monaco.editor.registerEditorOpener({
    openCodeEditor(_, resource, target) {
      const path = pathOfUri(resource.toString());
      const model = isLibraryTab(path) ? monaco.editor.getModel(resource) : null;
      if (!model) return false;
      const [line, column] = !target ? [1, 1] : 'startLineNumber' in target ? [target.startLineNumber, target.startColumn] : [target.lineNumber, target.column];
      // A package without declarations is one line of ours: what there is to read is its code.
      const untyped = uriOf(path) === AMBIENT_PATH ? /declare module '([^'*]+)'/.exec(model.getLineContent(line))?.[1] : undefined;
      if (untyped) openCodeIn(`node_modules/${untyped}`, 'index.d.ts').catch(onError);
      else show(path, line, column);
      return true;
    },
  });
  return () => opener.dispose();
}

/** After the declarations changed: what is open of a library is the installed version, or closed. */
export function refreshLibraries(): void {
  const libs = declarations();
  const outdated: Monaco.editor.ITextModel[] = [];
  for (const model of monaco.editor.getModels()) {
    const path = pathOfUri(model.uri.toString());
    if (model.uri.scheme !== 'file' || !path.startsWith('node_modules/') || !isLibraryTab(path)) continue;
    const held = libs[uriOf(path)]?.content;
    if (held !== undefined) {
      if (model.getValue() !== held) model.setValue(held);
    } else if (!fetched.has(path) || fetched.get(path) !== versionAt(placeOf(path)!.dir)) outdated.push(model);
  }
  for (const model of outdated) {
    const path = pathOfUri(model.uri.toString());
    fetched.delete(path);
    useVfs.getState().closeTab(path);
    model.dispose();
  }
}
