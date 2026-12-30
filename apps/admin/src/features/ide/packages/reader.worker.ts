import { readAssemblies, readSource, readTypes } from './reader';

const operations = { readTypes, readSource, readAssemblies };
export type Operations = typeof operations;

self.onmessage = async ({ data }: MessageEvent<{ id: number; name: keyof Operations; args: unknown[] }>) => {
  try {
    const result = await (operations[data.name] as (...args: unknown[]) => Promise<unknown>)(...data.args);
    self.postMessage({ id: data.id, result });
  } catch (error) {
    self.postMessage({ id: data.id, error: (error as Error).message });
  }
};
