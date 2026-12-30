import { startActivity, type ActivityKind, type Tracked } from '../../site-source/activity';
import type { Operations, Reply } from './reader.worker';

export type { InstalledPackage, PackageSource, PackageTypes } from './reader';

let worker: Worker | undefined;
let asked = 0;
const waiting = new Map<number, { resolve: (result: never) => void; reject: (error: Error) => void; activity: Tracked }>();
const SHOWN_AS: Record<keyof Operations, ActivityKind> = { readTypes: 'packages', readSource: 'package', readAssemblies: 'assemblies' };
type Args<K extends keyof Operations> = Parameters<Operations[K]> extends [unknown, ...infer Rest] ? Rest : never;

function start(): Worker {
  const created = new Worker(new URL('./reader.worker.ts', import.meta.url), { type: 'module' });
  created.onmessage = ({ data }: MessageEvent<Reply>) => {
    const caller = waiting.get(data.id);
    if (data.progress) {
      caller?.activity.update(data.progress);
      return;
    }
    waiting.delete(data.id);
    caller?.activity.done();
    if (data.error !== undefined) caller?.reject(new Error(data.error));
    else caller?.resolve(data.result as never);
  };
  // It did not load, or ran out of memory: the next call starts another.
  created.onerror = () => {
    created.terminate();
    worker = undefined;
    for (const { reject, activity } of waiting.values()) {
      activity.done();
      reject(new Error('The package reader stopped. Try again.'));
    }
    waiting.clear();
  };
  return created;
}

/** Runs one of `reader.ts`'s operations in its worker: unpacking a large package would freeze the page. */
export function inReader<K extends keyof Operations>(name: K, ...args: Args<K>): ReturnType<Operations[K]> {
  worker ??= start();
  const id = ++asked;
  return new Promise((resolve, reject) => {
    waiting.set(id, { resolve, reject, activity: startActivity(SHOWN_AS[name]) });
    worker!.postMessage({ id, name, args });
  }) as ReturnType<Operations[K]>;
}
