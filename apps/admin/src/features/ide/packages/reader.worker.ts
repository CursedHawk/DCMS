import { readAssemblies, readSource, readTypes, type InstalledPackage, type Report } from './reader';

const operations = {
  readTypes: (report: Report, packages: InstalledPackage[]) => readTypes(packages, report),
  readSource: (report: Report, name: string, version: string, file?: string) => readSource(name, version, file, report),
  readAssemblies: (report: Report, packages: InstalledPackage[], framework: string[]) => readAssemblies(packages, framework, report),
};
export type Operations = typeof operations;

export interface Reply {
  id: number;
  /** Says how far it is; the answer is still to come. */
  progress?: { done: number; total: number; item: string };
  result?: unknown;
  error?: string;
}

const REPORT_EVERY_MS = 100;

self.onmessage = async ({ data }: MessageEvent<{ id: number; name: keyof Operations; args: unknown[] }>) => {
  const reply = (rest: Omit<Reply, 'id'>) => self.postMessage({ id: data.id, ...rest } satisfies Reply);
  let latest: Reply['progress'];
  let timer: ReturnType<typeof setTimeout> | undefined;
  // The latest always goes out, if a little later: the next may be a long download away.
  const report: Report = (done, total, item) => {
    latest = { done, total, item };
    timer ??= setTimeout(() => {
      timer = undefined;
      reply({ progress: latest });
    }, REPORT_EVERY_MS);
  };
  try {
    reply({ result: await (operations[data.name] as (...args: unknown[]) => Promise<unknown>)(report, ...data.args) });
  } catch (error) {
    reply({ error: (error as Error).message });
  } finally {
    clearTimeout(timer);
  }
};
