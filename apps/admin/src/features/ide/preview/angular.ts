import { constructorParametersDownlevelTransform as jitTransform } from '@angular/compiler-cli/private/tooling';
import ts from 'typescript';
import type { EsbuildMessage } from './problems';

/**
 * Angular for the preview's bundler: components keep their decorators and are compiled by
 * `@angular/compiler` in the page (just in time), as Angular's own CLI does for unit tests. The
 * published site is compiled ahead of time by `ng build`, which also type-checks the templates;
 * here the editor's language service does that.
 */

const OPTIONS: ts.CompilerOptions = {
  target: ts.ScriptTarget.ES2022,
  module: ts.ModuleKind.ESNext,
  moduleResolution: ts.ModuleResolutionKind.Bundler,
  // Both as the Angular CLI sets them.
  useDefineForClassFields: false,
  experimentalDecorators: true,
  isolatedModules: true,
  noLib: true,
  types: [],
};

export interface AngularCompiler {
  /** A project file as the JavaScript to bundle, or what is wrong with it. */
  compile(path: string): { js: string } | { errors: EsbuildMessage[] };
}

/** `css` gives a component's stylesheet with its imports inlined. `resolve` finds a file relative to another. */
export async function angularCompiler(
  files: Readonly<Record<string, string>>,
  resolve: (importer: string, spec: string) => string | null,
  css: (path: string) => Promise<string>,
): Promise<AngularCompiler> {
  const sources = new Map<string, ts.SourceFile>();
  const errors = new Map<string, EsbuildMessage[]>();
  for (const path of Object.keys(files)) {
    if (!/\.[cm]?tsx?$/.test(path) || path.endsWith('.d.ts')) continue;
    const { text, problems } = await inlineResources(path, files, resolve, css);
    if (problems.length > 0) errors.set(path, problems);
    sources.set(path, ts.createSourceFile(path, text, ts.ScriptTarget.ES2022, true));
  }
  // The transform asks what a name refers to, so it needs a program; packages stay unresolved,
  // which it takes for a value, as an injected class is.
  const program = ts.createProgram({
    rootNames: [...sources.keys()],
    options: OPTIONS,
    host: {
      getSourceFile: (path) => sources.get(path),
      fileExists: (path) => sources.has(path),
      readFile: (path) => sources.get(path)?.text,
      writeFile: () => {},
      getDefaultLibFileName: () => 'lib.d.ts',
      getCurrentDirectory: () => '',
      getCanonicalFileName: (path) => path,
      useCaseSensitiveFileNames: () => true,
      getNewLine: () => '\n',
      resolveModuleNameLiterals: (names, importer) =>
        names.map(({ text }) => {
          const path = /^\.{1,2}\//.test(text) ? resolve(importer, text) : null;
          if (!path || !sources.has(path)) return { resolvedModule: undefined };
          return { resolvedModule: { resolvedFileName: path, extension: path.slice(path.lastIndexOf('.')), isExternalLibraryImport: false } };
        }),
    },
  });
  const transformers = { before: [jitTransform(program)] };

  return {
    compile(path) {
      const source = program.getSourceFile(path);
      if (!source) return { errors: [{ text: `File not found: ${path}` }] };
      const found = [...(errors.get(path) ?? []), ...program.getSyntacticDiagnostics(source).map((d) => message(source, d.start ?? 0, ts.flattenDiagnosticMessageText(d.messageText, '\n')))];
      if (found.length > 0) return { errors: found };
      let js = '';
      program.emit(source, (_, text) => (js = text), undefined, false, transformers);
      return { js };
    },
  };
}

function message(source: ts.SourceFile, at: number, text: string): EsbuildMessage {
  const { line, character } = source.getLineAndCharacterOfPosition(at);
  return { text, location: { file: source.fileName, line: line + 1, column: character, lineText: source.text.split('\n')[line] } };
}

/**
 * `templateUrl` and `styleUrl(s)` replaced by what they name: the page has no server to ask. Each
 * stays on its own line, so a position in the result is a position in the file.
 */
async function inlineResources(
  path: string,
  files: Readonly<Record<string, string>>,
  resolve: (importer: string, spec: string) => string | null,
  css: (path: string) => Promise<string>,
): Promise<{ text: string; problems: EsbuildMessage[] }> {
  const text = files[path];
  const problems: EsbuildMessage[] = [];
  if (!/\b(templateUrl|styleUrls?)\b/.test(text)) return { text, problems };
  const source = ts.createSourceFile(path, text, ts.ScriptTarget.ES2022, true);
  const edits: { start: number; end: number; text: string }[] = [];

  const read = async (node: ts.Expression, style: boolean): Promise<string> => {
    const spec = ts.isStringLiteralLike(node) ? node.text : undefined;
    const target = spec === undefined ? null : resolve(path, /^\.{0,2}\//.test(spec) ? spec : `./${spec}`);
    if (!target) {
      problems.push(message(source, node.getStart(), spec === undefined ? 'The address must be a plain string.' : `Cannot find ${spec}.`));
      return '""';
    }
    if (style && !target.endsWith('.css')) {
      problems.push(message(source, node.getStart(), `The preview does not compile ${target.slice(target.lastIndexOf('.') + 1).toUpperCase()}: use CSS for ${target}.`));
      return '""';
    }
    return JSON.stringify(style ? await css(target) : files[target]);
  };

  const visit = async (node: ts.Node): Promise<void> => {
    const options = ts.isDecorator(node) && ts.isCallExpression(node.expression) ? node.expression.arguments[0] : undefined;
    if (options && ts.isObjectLiteralExpression(options)) {
      const property = (...names: string[]) =>
        options.properties.find((p): p is ts.PropertyAssignment => ts.isPropertyAssignment(p) && names.includes(p.name.getText()));
      const replace = (p: ts.PropertyAssignment, by: string) => {
        edits.push({ start: p.getStart(), end: p.end, text: by + '\n'.repeat(p.getText().split('\n').length - 1) });
      };
      const template = property('templateUrl');
      if (template) replace(template, `template: ${await read(template.initializer, false)}`);
      const urls = property('styleUrls', 'styleUrl');
      if (urls) {
        const list = ts.isArrayLiteralExpression(urls.initializer) ? [...urls.initializer.elements] : [urls.initializer];
        const styles: string[] = [];
        for (const url of list) styles.push(await read(url, true));
        // A component may have both, and an object only one `styles`.
        const own = property('styles');
        if (own) {
          styles.push(`...[${own.initializer.getText()}].flat()`);
          replace(own, '"stylesMoved": 0');
        }
        replace(urls, `styles: [${styles.join(', ')}]`);
      }
    }
    for (const child of node.getChildren()) await visit(child);
  };
  await visit(source);

  let out = text;
  for (const e of edits.sort((a, b) => b.start - a.start)) out = out.slice(0, e.start) + e.text + out.slice(e.end);
  return { text: out, problems };
}
