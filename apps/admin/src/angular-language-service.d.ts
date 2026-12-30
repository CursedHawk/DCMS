/** As vite-plugin-angular.ts rewrites it: the bundle's factory, given TypeScript and a stand-in for Node's `require`. */
declare module '@angular/language-service/bundles/language-service.js' {
  import type ts from 'typescript';
  export default function load(provided: { typescript: typeof ts }, require: (id: string) => unknown): {
    initialize: ts.server.PluginModuleFactory;
  };
}

/** Monaco's TypeScript providers, which its own typings leave out. Each asks the worker `ask` gives for a file. */
declare module 'monaco-editor/esm/vs/language/typescript/tsMode.js' {
  import type * as Monaco from 'monaco-editor';
  type Ask = (uri: Monaco.Uri) => Promise<unknown>;
  type L = typeof Monaco.languages;
  type Provider<R extends (...args: never[]) => unknown> = Parameters<R>[1];
  export class LibFiles { constructor(ask: Ask); }
  export const SuggestAdapter: new (ask: Ask) => Provider<L['registerCompletionItemProvider']>;
  export const SignatureHelpAdapter: new (ask: Ask) => Provider<L['registerSignatureHelpProvider']>;
  export const QuickInfoAdapter: new (ask: Ask) => Provider<L['registerHoverProvider']>;
  export const DefinitionAdapter: new (libs: LibFiles, ask: Ask) => Provider<L['registerDefinitionProvider']>;
  export const ReferenceAdapter: new (libs: LibFiles, ask: Ask) => Provider<L['registerReferenceProvider']>;
  export const RenameAdapter: new (libs: LibFiles, ask: Ask) => Provider<L['registerRenameProvider']>;
  export const CodeActionAdaptor: new (ask: Ask) => Provider<L['registerCodeActionProvider']>;
}
