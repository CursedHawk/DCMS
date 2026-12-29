import ts from 'typescript';

/**
 * What the editor's TypeScript worker and an agent's checks (typecheck.worker.ts) share, so both
 * say what the site's own compiler would: the site's tsconfig, TypeScript's libraries, and which
 * errors are about what a browser was not given rather than about the code.
 */

const libSources = import.meta.glob('/node_modules/typescript/lib/lib.*.d.ts', {
  query: '?raw',
  import: 'default',
  eager: true,
}) as Record<string, string>;

/** TypeScript's own declarations by file name (`lib.dom.d.ts`). */
export const TS_LIBS = new Map(Object.entries(libSources).map(([path, text]) => [path.slice(path.lastIndexOf('/') + 1), text]));

export interface Project {
  options: ts.CompilerOptions;
  /** Where the code tsconfig.json covers lives; the rest (vite.config.ts, scripts) runs in Node. */
  folders: string[];
}

/** The options the site's tsconfig.json asks for, over `base`. `root` is where its paths start. */
export function readProject(read: (path: string) => string | undefined, root: string, base: ts.CompilerOptions): Project {
  const host: ts.ParseConfigHost = {
    useCaseSensitiveFileNames: true,
    readDirectory: () => [],
    fileExists: (path) => read(path) !== undefined,
    readFile: read,
  };
  const load = (name: string): ts.ParsedCommandLine | null => {
    const text = read(root + name);
    if (text === undefined) return null;
    try {
      return ts.parseJsonConfigFileContent(ts.parseConfigFileTextToJson(name, text).config ?? {}, host, root, undefined, root + name);
    } catch {
      return null; // Half-typed, or it extends something that is not here.
    }
  };
  let parsed = load('tsconfig.json');
  // Vite's own scaffold: tsconfig.json only lists the real ones, the page's first.
  const reference = (parsed?.raw as { references?: { path?: string }[] } | undefined)?.references?.[0]?.path;
  if (reference) parsed = load(reference.replace(/^\.\//, '')) ?? parsed;
  const include = (parsed?.raw as { include?: unknown } | undefined)?.include;
  return {
    options: {
      ...base,
      ...parsed?.options,
      // How the editor holds the files, not how the site is checked.
      typeRoots: base.typeRoots,
      allowNonTsExtensions: true,
      allowJs: true,
      resolveJsonModule: true,
      skipLibCheck: true,
      // A bundler takes `./x.tsx`, and nothing is emitted.
      allowImportingTsExtensions: true,
      noEmit: true,
      composite: false,
      declaration: false,
      isolatedDeclarations: false,
      // Style, not mistakes: the site builds all the same. The editor greys out what is unused.
      noUnusedLocals: false,
      noUnusedParameters: false,
      verbatimModuleSyntax: false,
      erasableSyntaxOnly: false,
      // A package's stylesheet (`swiper/css`) is not among the declarations held here.
      noUncheckedSideEffectImports: false,
    },
    folders: Array.isArray(include)
      ? include.filter((i): i is string => typeof i === 'string').map((i) => root + i.replace(/^\.\//, '').replace(/[^/]*[*?].*$/, ''))
      : [root],
  };
}

/** The files a program starts from: the project's own and the ambient declarations. A package's are read when something imports it. */
export const isRootFile = (path: string): boolean => !path.endsWith('.json') && (!path.includes('/node_modules/') || path.includes('/node_modules/@dcms'));

/** The folders right under `dir`, among `paths`. */
export function foldersIn(dir: string, paths: Iterable<string>): string[] {
  const prefix = dir.endsWith('/') ? dir : `${dir}/`;
  const found = new Set<string>();
  for (const path of paths) {
    const end = path.startsWith(prefix) ? path.indexOf('/', prefix.length) : -1;
    if (end > 0) found.add(path.slice(prefix.length, end));
  }
  return [...found];
}

const NODE_MODULE = /^(node:.+|assert|buffer|child_process|crypto|events|fs|fs\/promises|http|https|module|os|path|process|stream|url|util|zlib)$/;
const NODE_NAME = /'(__dirname|__filename|global|NodeJS)'/;

/** Follow from a value being `any`: an implicit any, type arguments on it, a type looked up in it. */
const FROM_ANY = new Set([2347, 2503, 2694, 2709, 7005, 7006, 7016, 7019, 7031, 7034, 7053]);

const packageOf = (specifier: string) => /^(@[^/]+\/)?[^/]+/.exec(specifier)?.[0] ?? specifier;
/** `@/x`, `~/x`, `#x`: never a package's name, so an alias of the site's bundler. */
const isAlias = (specifier: string) => /^(@\/|~|#|\$)/.test(specifier);

/**
 * A file's type errors, without those the site's own check would not report. The editor holds the
 * packages' declarations but not their code, and not Node's at all.
 *
 * @param libs The paths of the declarations it does hold.
 */
export function typeErrors(service: ts.LanguageService, file: string, project: Project, libs: Iterable<string>): ts.Diagnostic[] {
  const found = service.getSemanticDiagnostics(file);
  if (found.length === 0) return found;
  const program = service.getProgram();
  const source = program?.getSourceFile(file);
  if (!program || !source) return found;

  const paths = [...libs];
  const installed = (name: string) => paths.some((p) => p.includes(`/node_modules/${name}/`));
  const node = project.options.types?.includes('node') || !project.folders.some((f) => file.startsWith(f));
  const unknowable = (specifier: string) =>
    isAlias(specifier) || (node && NODE_MODULE.test(specifier)) || (!/^[./]/.test(specifier) && installed(packageOf(specifier)));

  const checker = program.getTypeChecker();
  const importsAny = source.statements.some((s) => {
    if (!ts.isImportDeclaration(s) || !ts.isStringLiteral(s.moduleSpecifier)) return false;
    const module = checker.getSymbolAtLocation(s.moduleSpecifier);
    // `declare module 'x';` stands for a package without declarations.
    return module ? (module.declarations ?? []).some((d) => ts.isModuleDeclaration(d) && !d.body) : unknowable(s.moduleSpecifier.text);
  });

  return found.filter((d) => {
    if (d.code === 2307 || d.code === 7016) {
      const specifier = source.text.slice(d.start ?? 0, (d.start ?? 0) + (d.length ?? 0)).replace(/^['"`]|['"`]$/g, '');
      if (unknowable(specifier)) return false;
    }
    if (node && (d.code === 2580 || d.code === 2591 || ((d.code === 2304 || d.code === 2503) && NODE_NAME.test(ts.flattenDiagnosticMessageText(d.messageText, ' '))))) return false;
    return !(importsAny && FROM_ANY.has(d.code));
  });
}
