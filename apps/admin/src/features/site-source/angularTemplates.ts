import type * as Monaco from 'monaco-editor';
import * as adapters from 'monaco-editor/esm/vs/language/typescript/tsMode.js';
import { LEGEND, encodeTokens, fromTypeScript } from './semanticTokens';
import { typeWorker } from './typeMarkers';

/**
 * The editor's help inside an Angular project's `.html` templates: Monaco's own TypeScript
 * providers, asked about a template, which Angular's service in the same worker (angularService.ts)
 * answers. Returns what takes them away again: another site's `.html` files are plain pages.
 */
export function registerAngularTemplates(monaco: typeof Monaco): () => void {
  const { languages } = monaco;
  const ask = async (uri: Monaco.Uri) => {
    const model = monaco.editor.getModel(uri);
    if (!model) throw new Error('The template was closed.');
    return typeWorker(monaco, model);
  };
  const libFiles = new adapters.LibFiles(ask);
  const suggest = new adapters.SuggestAdapter(ask);

  const registered = [
    languages.registerCompletionItemProvider('html', {
      triggerCharacters: ['.', '<', '[', '(', '*', '#', '@', '{', '"', ' '],
      provideCompletionItems: (...args) => suggest.provideCompletionItems(...args),
      resolveCompletionItem: (...args) => suggest.resolveCompletionItem?.(...args),
    }),
    languages.registerSignatureHelpProvider('html', new adapters.SignatureHelpAdapter(ask)),
    languages.registerHoverProvider('html', new adapters.QuickInfoAdapter(ask)),
    languages.registerDefinitionProvider('html', new adapters.DefinitionAdapter(libFiles, ask)),
    languages.registerReferenceProvider('html', new adapters.ReferenceAdapter(libFiles, ask)),
    languages.registerRenameProvider('html', new adapters.RenameAdapter(libFiles, ask)),
    languages.registerCodeActionProvider('html', new adapters.CodeActionAdaptor(ask)),
    languages.registerDocumentRangeSemanticTokensProvider('html', {
      getLegend: () => LEGEND,
      async provideDocumentRangeSemanticTokens(model, range) {
        const start = model.getOffsetAt(range.getStartPosition());
        const worker = (await ask(model.uri)) as unknown as { getEncodedSemanticClassifications(file: string, start: number, length: number): Promise<number[]> };
        const spans = await worker.getEncodedSemanticClassifications(model.uri.toString(), start, model.getOffsetAt(range.getEndPosition()) - start);
        return model.isDisposed() ? null : encodeTokens(model, fromTypeScript(spans));
      },
    }),
  ];
  return () => registered.forEach((r) => r.dispose());
}
