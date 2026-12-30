/// <reference lib="webworker" />
import { initialize } from 'monaco-editor/esm/vs/editor/editor.worker.js';
import ts from 'typescript';
import type { AngularProject } from './angularService';
import { hasAngularService } from './framework';
import { foldersIn, isRootFile, readProject, TS_LIBS, typeErrors, type Project } from './tsProject';

const ROOT = 'file:///';
const KINDS: Record<string, ts.ScriptKind> = {
  ts: ts.ScriptKind.TS,
  mts: ts.ScriptKind.TS,
  cts: ts.ScriptKind.TS,
  tsx: ts.ScriptKind.TSX,
  jsx: ts.ScriptKind.JSX,
  json: ts.ScriptKind.JSON,
};

/** `lib.dom.d.ts`, or `dom` as the page's own options name it. */
const library = (file: string) => TS_LIBS.get(file) ?? TS_LIBS.get(`lib.${file}.d.ts`);
/** One of those opened in the editor (go to definition), where it is a file at the root. */
const isLibrary = (uri: string) => uri.startsWith(ROOT) && TS_LIBS.has(uri.slice(ROOT.length));

const isTemplate = (uri: string) => uri.endsWith('.html');
/** What an Angular component names: here for its service, and no code. */
const isResource = (uri: string) => /\.(html|css|scss|less)$/.test(uri);

/** A file as Angular's service names it, by its path, and back. */
const toPath = (uri: string) => decodeURIComponent(uri.slice(ROOT.length - 1));
const toUri = (path: string) => ROOT + path.slice(1);

/** `answer` with the files it names (definitions, references, edits) as the editor names them. */
function toUris<T>(answer: T, angular: boolean): T {
  if (!angular || typeof answer !== 'object' || answer === null) return answer;
  if (Array.isArray(answer)) return answer.map((a) => toUris(a, true)) as T;
  return Object.fromEntries(
    Object.entries(answer).map(([key, value]) => [key, key === 'fileName' && typeof value === 'string' ? toUri(value) : toUris(value, true)]),
  ) as T;
}

/** What Monaco hands its workers. */
interface Context {
  getMirrorModels(): { uri: { toString(skipEncoding?: boolean): string }; version: number; getValue(): string }[];
}
type Libs = Record<string, { content: string; version: number }>;
interface CreateData {
  compilerOptions: ts.CompilerOptions;
  extraLibs: Libs;
}

/** Plain data: a diagnostic holds its SourceFile, which a worker cannot post. */
const plain = ({ category, code, start, length, messageText, reportsUnnecessary, reportsDeprecated }: ts.Diagnostic) => ({
  category,
  code,
  start,
  length,
  messageText,
  reportsUnnecessary,
  reportsDeprecated,
});

/**
 * The TypeScript worker behind Monaco's client, answering what the site's own compiler would.
 * Monaco 0.52 brings TypeScript 5.4 and one fixed set of options; this one runs the version the
 * site templates install, with the site's tsconfig. The methods Monaco calls are the language
 * service's own, by name; those that differ are written out.
 */
class TypeScriptWorker {
  private libs: Libs;
  private project: { key: string; value: Project } | undefined;
  readonly service: ts.LanguageService;
  private angularProject: Promise<AngularProject | null> | undefined;
  private angularLibs: { of: Libs; map: Map<string, string> } | undefined;

  constructor(
    private readonly ctx: Context,
    private readonly data: CreateData,
  ) {
    this.libs = data.extraLibs;
    const read = (file: string) => this.read(file);
    this.service = ts.createLanguageService({
      getCompilationSettings: () => this.settings().options,
      getScriptFileNames: () =>
        [...ctx.getMirrorModels().map((m) => m.uri.toString()), ...Object.keys(this.libs)].filter((f) => isRootFile(f) && !isLibrary(f) && !isResource(f)),
      getScriptVersion: (file) => (library(file) !== undefined ? '1' : String(this.model(file)?.version ?? this.libs[file]?.version ?? '')),
      getScriptSnapshot: (file) => {
        const text = read(file);
        return text === undefined ? undefined : ts.ScriptSnapshot.fromString(text);
      },
      getScriptKind: (file) => KINDS[file.slice(file.lastIndexOf('.') + 1)] ?? ts.ScriptKind.JS,
      getCurrentDirectory: () => '',
      getDefaultLibFileName: (options) => ts.getDefaultLibFileName(options),
      fileExists: (file) => read(file) !== undefined,
      readFile: read,
      getDirectories: (dir) => foldersIn(dir, Object.keys(this.libs)),
    });
  }

  private model(file: string) {
    return this.ctx.getMirrorModels().find((m) => m.uri.toString() === file || m.uri.toString(true) === file);
  }

  /** `file` as the program names it (a model's URI writes `@types` as `%40types`); undefined when nothing imports it. */
  known(file: string): string | undefined {
    const program = this.service.getProgram();
    return [file, decodeURIComponent(file)].find((name) => program?.getSourceFile(name));
  }

  private read(file: string): string | undefined {
    return library(file) ?? this.model(file)?.getValue() ?? this.libs[file]?.content;
  }

  /**
   * Angular's service over every file of the project, or null: another kind of site, or it could not
   * be loaded, and TypeScript's own answers for the `.ts` files.
   */
  private async angular(): Promise<ts.LanguageService | null> {
    const manifest = this.model(`${ROOT}package.json`)?.getValue();
    if (!manifest || !hasAngularService({ 'package.json': manifest })) return null;
    this.angularProject ??= import('./angularService').then(
      (m) => m.createAngularProject(),
      (error) => {
        console.warn('The Angular language service could not be loaded.', error);
        return null;
      },
    );
    const project = await this.angularProject;
    if (!project) return null;
    if (this.angularLibs?.of !== this.libs) {
      this.angularLibs = { of: this.libs, map: new Map(Object.entries(this.libs).map(([uri, { content }]) => [toPath(uri), content])) };
    }
    const models = this.ctx.getMirrorModels().filter((m) => m.uri.toString().startsWith(ROOT) && !isLibrary(m.uri.toString()) && !m.uri.toString().includes('/node_modules/'));
    try {
      return project.update(new Map(models.map((m) => [toPath(m.uri.toString()), { version: m.version, text: () => m.getValue() }])), this.angularLibs.map);
    } catch (error) {
      // Not asked again until the page is opened anew: it would fail at every keystroke.
      console.warn('The Angular language service could not read the project.', error);
      this.angularProject = Promise.resolve(null);
      return null;
    }
  }

  /** The service to ask about `file`, and its name for it; undefined when nothing knows the file. */
  async ask(file: string): Promise<{ service: ts.LanguageService; name: string; angular: boolean } | undefined> {
    if (isLibrary(file)) return undefined;
    const angular = file.includes('/node_modules/') ? null : await this.angular();
    if (angular) return { service: angular, name: toPath(file), angular: true };
    const name = this.known(file);
    return name === undefined ? undefined : { service: this.service, name, angular: false };
  }

  /** Read again when a tsconfig changed: they can extend each other. */
  private settings(): Project {
    const key = this.ctx
      .getMirrorModels()
      .filter((m) => /\/tsconfig[^/]*\.json$/.test(m.uri.toString()))
      .map((m) => `${m.uri.toString()}@${m.version}`)
      .join();
    if (this.project?.key !== key) this.project = { key, value: readProject((file) => this.read(file), ROOT, this.data.compilerOptions) };
    return this.project.value;
  }

  async updateExtraLibs(libs: Libs) {
    this.libs = libs;
    // TypeScript keeps "module not found" for a file that did not change itself.
    this.service.cleanupSemanticCache();
  }

  async getLibFiles() {
    return Object.fromEntries(TS_LIBS);
  }

  async getSyntacticDiagnostics(file: string) {
    if (isTemplate(file)) return []; // Angular reports those with the rest.
    return isLibrary(file) ? [] : this.service.getSyntacticDiagnostics(file).map(plain);
  }

  async getSemanticDiagnostics(file: string) {
    const at = await this.ask(file);
    if (at?.angular) return typeErrors(at.service, at.name, readProject((f) => this.read(toUri(f)), '/', this.data.compilerOptions), this.angularLibs!.map.keys()).map(plain);
    return isLibrary(file) || isTemplate(file) ? [] : typeErrors(this.service, file, this.settings(), Object.keys(this.libs)).map(plain);
  }

  async getSuggestionDiagnostics(file: string) {
    const at = await this.ask(file);
    if (at?.angular) return at.service.getSuggestionDiagnostics(at.name).map(plain);
    return isLibrary(file) || isTemplate(file) ? [] : this.service.getSuggestionDiagnostics(file).map(plain);
  }

  async getCodeFixesAtPosition(file: string, start: number, end: number, codes: number[], format: ts.FormatCodeSettings) {
    try {
      const at = await this.ask(file);
      return at ? toUris(at.service.getCodeFixesAtPosition(at.name, start, end, codes, format, {}), at.angular) : [];
    } catch {
      return []; // TypeScript throws for a code it has no fix for.
    }
  }

  async provideInlayHints() {
    return []; // Off, as they were: nothing sets Monaco's inlay hint options.
  }

  /** Monaco asks for the file itself, under its own name for it. */
  async getDocumentHighlights(file: string, position: number) {
    const at = isTemplate(file) ? undefined : await this.ask(file);
    return at && toUris(at.service.getDocumentHighlights(at.name, position, [at.name]), at.angular);
  }

  /** What semanticTokens.ts turns into colours. */
  async getEncodedSemanticClassifications(file: string, start: number, length: number) {
    const at = isLibrary(file) ? { service: this.service, name: this.known(file) } : await this.ask(file);
    if (at?.name === undefined) return [];
    return at.service.getEncodedSemanticClassifications(at.name, { start, length }, ts.SemanticClassificationFormat.TwentyTwenty).spans;
  }
}

const SAME = [
  'getCompletionsAtPosition',
  'getCompletionEntryDetails',
  'getSignatureHelpItems',
  'getQuickInfoAtPosition',
  'getDefinitionAtPosition',
  'getReferencesAtPosition',
  'getNavigationTree',
  'getFormattingEditsForDocument',
  'getFormattingEditsForRange',
  'getFormattingEditsAfterKeystroke',
  'findRenameLocations',
  'getRenameInfo',
] as const satisfies readonly (keyof ts.LanguageService)[];
for (const name of SAME) {
  Object.defineProperty(TypeScriptWorker.prototype, name, {
    value: async function (this: TypeScriptWorker, file: string, ...args: unknown[]) {
      const at = await this.ask(file);
      if (!at) return undefined;
      // Of the code's shape, and of the text's: TypeScript's to answer, for its own files.
      if (at.angular && /^get(Navigation|Formatting)/.test(name)) {
        const known = isTemplate(file) ? undefined : this.known(file);
        return known === undefined ? undefined : (this.service[name] as (...all: unknown[]) => unknown)(known, ...args);
      }
      return toUris((at.service[name] as (...all: unknown[]) => unknown)(at.name, ...args), at.angular);
    },
  });
}

// What Monaco's own ts.worker.js does on its first message.
self.onmessage = () => {
  initialize((ctx, data) => new TypeScriptWorker(ctx as Context, data as CreateData));
};
