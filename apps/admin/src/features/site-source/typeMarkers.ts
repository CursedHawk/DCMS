import type * as Monaco from 'monaco-editor';
import { startActivity, type Tracked } from './activity';
import { codeOf, hasAngularService } from './framework';

/**
 * TypeScript's underlines, for the files on screen.
 *
 * Monaco's own pass gives its worker a file when that file is opened, and checks a file only when
 * that file changes: an import of one added since, of a `.jsx` or of a `.json` was an error, and
 * stayed one after it was fixed elsewhere. This gives the worker every file it can import before
 * asking, and asks again whenever any of them changes.
 */

const OWNER = 'typescript-errors';
const DELAY_MS = 400;
const IMPORTABLE = new Set(['typescript', 'javascript', 'json', 'jsonc']);
/** What an Angular component names besides (its template and styles). */
const RESOURCES = new Set(['html', 'css', 'scss', 'less']);

const angularNow = (monaco: typeof Monaco) => {
  const manifest = monaco.editor.getModel(monaco.Uri.parse('file:///package.json'))?.getValue();
  return manifest !== undefined && hasAngularService({ 'package.json': manifest });
};

let holds = 0;
let loading: Tracked | undefined;
let waiting: (() => void)[] = [];
let schedule = () => {};

/** Until the returned function is called, types are still on their way: only syntax is checked. */
export function holdTypeErrors(): () => void {
  if (holds++ === 0) loading = startActivity('types');
  let held = true;
  return () => {
    if (!held) return;
    held = false;
    if (--holds > 0) return;
    loading?.done();
    waiting.forEach((resolve) => resolve());
    waiting = [];
    schedule();
  };
}

/** Resolves once no types are on their way. */
export const typesReady = (): Promise<void> => (holds === 0 ? Promise.resolve() : new Promise((resolve) => waiting.push(resolve)));

/** The checker for `model`'s language, holding every file of the project. */
export async function typeWorker(monaco: typeof Monaco, model: Monaco.editor.ITextModel) {
  const ts = monaco.languages.typescript;
  const get = await (model.getLanguageId() === 'javascript' ? ts.getJavaScriptWorker() : ts.getTypeScriptWorker());
  const angular = angularNow(monaco);
  const project = monaco.editor
    .getModels()
    .filter((m) => m.uri.scheme === 'file' && (IMPORTABLE.has(m.getLanguageId()) || (angular && RESOURCES.has(m.getLanguageId()))));
  return get(model.uri, ...project.map((m) => m.uri));
}

type Diagnostic = Monaco.languages.typescript.Diagnostic & { reportsUnnecessary?: object; reportsDeprecated?: object };

const flatten = (message: Diagnostic['messageText'], indent = 0): string =>
  typeof message === 'string'
    ? message
    : [`${'  '.repeat(indent)}${message.messageText}`, ...(message.next ?? []).map((n) => flatten(n, indent + 1))].join('\n');

export function startTypeMarkers(monaco: typeof Monaco): void {
  const { MarkerSeverity, MarkerTag } = monaco;
  // By TypeScript's DiagnosticCategory: warning, error, suggestion, message.
  const severities = [MarkerSeverity.Warning, MarkerSeverity.Error, MarkerSeverity.Hint, MarkerSeverity.Info];

  // A diff's or a merge's text is no file of the project, and a package's declarations are not the author's.
  const checked = (model: Monaco.editor.ITextModel) =>
    model.isAttachedToEditor() &&
    model.uri.scheme !== 'inmemory' &&
    !model.uri.path.includes('/node_modules/') &&
    (['typescript', 'javascript'].includes(model.getLanguageId()) || (model.getLanguageId() === 'html' && angularNow(monaco)));

  async function check(model: Monaco.editor.ITextModel): Promise<void> {
    const version = model.getVersionId();
    const uri = model.uri.toString();
    const worker = await typeWorker(monaco, model);
    const semantic = holds === 0;
    const found = (
      await Promise.all([
        worker.getSyntacticDiagnostics(uri),
        semantic && model.getLanguageId() !== 'javascript' ? worker.getSemanticDiagnostics(uri) : [],
        semantic ? worker.getSuggestionDiagnostics(uri) : [],
      ])
    ).flat() as Diagnostic[];
    // Changed meanwhile: the check that change scheduled answers.
    if (model.isDisposed() || model.getVersionId() !== version || semantic !== (holds === 0)) return;
    monaco.editor.setModelMarkers(
      model,
      OWNER,
      found.map((d) => {
        const start = model.getPositionAt(d.start ?? 0);
        const end = model.getPositionAt((d.start ?? 0) + (d.length ?? 1));
        return {
          severity: severities[d.category] ?? MarkerSeverity.Info,
          startLineNumber: start.lineNumber,
          startColumn: start.column,
          endLineNumber: end.lineNumber,
          endColumn: end.column,
          message: flatten(d.messageText),
          code: codeOf(d.code),
          tags: [...(d.reportsUnnecessary ? [MarkerTag.Unnecessary] : []), ...(d.reportsDeprecated ? [MarkerTag.Deprecated] : [])],
        };
      }),
    );
  }

  let timer: ReturnType<typeof setTimeout> | undefined;
  let checking: Tracked | undefined;
  schedule = () => {
    clearTimeout(timer);
    timer = setTimeout(() => {
      checking?.done();
      // Every pause in typing is followed by a check: only a long one is worth a word.
      const mine = (checking = startActivity('checking', 1000));
      // A worker replaced mid-question rejects; what replaced it schedules the next check.
      void Promise.allSettled(monaco.editor.getModels().filter(checked).map(check)).then(mine.done);
    }, DELAY_MS);
  };

  const watch = (model: Monaco.editor.ITextModel) => {
    model.onDidChangeAttached(schedule);
    model.onDidChangeContent(() => (IMPORTABLE.has(model.getLanguageId()) || RESOURCES.has(model.getLanguageId())) && schedule());
    schedule();
  };
  monaco.editor.getModels().forEach(watch);
  monaco.editor.onDidCreateModel(watch);
  monaco.editor.onWillDisposeModel(schedule);
  for (const defaults of [monaco.languages.typescript.typescriptDefaults, monaco.languages.typescript.javascriptDefaults]) {
    defaults.onDidChange(schedule);
    defaults.onDidExtraLibsChange(schedule);
  }
}
