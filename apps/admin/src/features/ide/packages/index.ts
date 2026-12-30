import type { Operations } from './reader.worker';

export type { InstalledPackage, PackageSource, PackageTypes } from './reader';

let worker: Worker | undefined;
let asked = 0;
const waiting = new Map<number, { resolve: (result: never) => void; reject: (error: Error) => void }>();

function start(): Worker {
  const created = new Worker(new URL('./reader.worker.ts', import.meta.url), { type: 'module' });
  created.onmessage = ({ data }: MessageEvent<{ id: number; result?: never; error?: string }>) => {
    const caller = waiting.get(data.id);
    waiting.delete(data.id);
    if (data.error !== undefined) caller?.reject(new Error(data.error));
    else caller?.resolve(data.result!);
  };
  // It did not load, or ran out of memory: the next call starts another.
  created.onerror = () => {
    created.terminate();
    worker = undefined;
    for (const { reject } of waiting.values()) reject(new Error('The package reader stopped. Try again.'));
    waiting.clear();
  };
  return created;
}

/** Runs one of `reader.ts`'s operations in its worker: unpacking a large package would freeze the page. */
export function inReader<K extends keyof Operations>(name: K, ...args: Parameters<Operations[K]>): ReturnType<Operations[K]> {
  worker ??= start();
  const id = ++asked;
  return new Promise((resolve, reject) => {
    waiting.set(id, { resolve, reject });
    worker!.postMessage({ id, name, args });
  }) as ReturnType<Operations[K]>;
}
