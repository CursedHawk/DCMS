import { expect, it, vi } from 'vitest';

type Libs = Record<string, { content: string; version: number }>;
interface Worker {
  updateExtraLibs(libs: Libs): Promise<void>;
  getQuickInfoAtPosition(file: string, position: number): Promise<{ displayParts?: { text: string }[] } | undefined>;
  getDefinitionAtPosition(file: string, position: number): Promise<readonly { fileName: string }[] | undefined>;
}

const started = vi.hoisted(() => ({ create: undefined as ((ctx: unknown, data: unknown) => unknown) | undefined }));
vi.mock('monaco-editor/esm/vs/editor/editor.worker.js', () => ({
  initialize: (create: (ctx: unknown, data: unknown) => unknown) => (started.create = create),
}));

it('sees a package whose types arrive after the file that imports it was first read', async () => {
  await import('./ts.worker');
  (self.onmessage as unknown as () => void)();
  const file = 'file:///functions/a.ts';
  const text = "import { charm } from 'typed-charm';\nexport const mine = charm;\n";
  const model = { uri: { toString: () => file }, version: 1, getValue: () => text };
  const worker = started.create!({ getMirrorModels: () => [model] }, { compilerOptions: { module: 99, moduleResolution: 100, allowNonTsExtensions: true }, extraLibs: {} }) as Worker;
  const shown = async () => (await worker.getQuickInfoAtPosition(file, text.indexOf('mine')))?.displayParts?.map((p) => p.text).join('');
  expect(await shown()).toContain('mine: any');

  const types = 'file:///node_modules/typed-charm/index.d.ts';
  await worker.updateExtraLibs({ [types]: { content: 'export declare const charm: string;', version: 1 } });
  expect(await shown()).toContain('mine: string');
  expect((await worker.getDefinitionAtPosition(file, text.lastIndexOf('charm')))?.[0].fileName).toBe(types);

  // And no longer once the package is removed.
  await worker.updateExtraLibs({});
  expect(await shown()).toContain('mine: any');
}, 30_000);
