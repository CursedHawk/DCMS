import type { Vivari as VivariClass, VivariProcess } from '@vivari/core';
import { runInProcess } from './esbuildInProcess';
import { fileForBrowser, isAngular, lockForBrowser, needsRestart, PORT, startCommand, type Files, type Published } from './prepare';

/**
 * Runs one site's dev server in this page, for the console that frames it.
 *
 * Nothing here is trusted with anything: the page is at an address of its own and holds no session.
 * What the site asks of the DCMS API goes through this page to the console, which decides (its
 * previewBridge). Only the console can be `parent`: the page's CSP lets nobody else frame it.
 */

type FromConsole =
  | { dcms: 'files'; files: Files; script: string }
  | { dcms: 'change'; put: Files; remove: string[] }
  | { dcms: 'reload' };

const DIR = '/site';
const frame = document.getElementById('site') as HTMLIFrameElement;
const say = (message: Record<string, unknown>) => parent.postMessage({ dcms: 'runner', ...message }, '*');
const failed = (error: unknown) => say({ phase: 'failed', text: error instanceof Error ? error.message : String(error) });

// Vivari's own files are served beside this one, as its package has them.
const { Vivari } = (await import(/* @vite-ignore */ `${location.origin}/vv/index.js`)) as { Vivari: typeof VivariClass };

let vivari: VivariClass | undefined;
let server: VivariProcess | undefined;
let files: Files = {};
let script = '';
/** One thing at a time: a change that arrives while packages install waits for them. */
let work: Promise<void> = Promise.resolve();
const next = (step: () => Promise<void>) => (work = work.then(step).catch(failed));

async function published(name: string, version: string): Promise<Published> {
  const response = await fetch(`https://registry.npmjs.org/${name}/${version}`);
  if (!response.ok) throw new Error(`${name}@${version} is not on npm, and this site's build tools need it to run in a browser.`);
  return (await response.json()) as Published;
}

async function run(args: string[], phase: string): Promise<VivariProcess> {
  const [command, ...rest] = args;
  const env = {
    NG_CLI_ANALYTICS: 'false',
    // Angular's compiler and its pool of workers otherwise block on shared memory in a way Vivari cannot serve.
    NG_BUILD_PARALLEL_TS: '0',
    PISCINA_DISABLE_ATOMICS: '1',
  };
  const process = await vivari!.spawn(command, rest, { cwd: DIR, env });
  void (async () => {
    for await (const text of process.output) say({ phase, output: text });
  })();
  return process;
}

let installed = '';

async function start(): Promise<void> {
  server?.kill();
  server = undefined;
  say({ phase: 'packages' });
  const { manifest, lock } = await lockForBrowser(files, published);
  await vivari!.fs.writeFile(`${DIR}/package.json`, manifest);
  await vivari!.fs.writeFile(`${DIR}/package-lock.json`, lock);
  if (installed !== lock) {
    if (installed) await vivari!.fs.rm(`${DIR}/node_modules`);
    const { status } = await vivari!.ensureDeps(DIR);
    if (status === 'missing') {
      const code = await (await run(['npm', 'ci', '--ignore-scripts', '--no-audit', '--no-fund'], 'packages')).exit;
      if (code !== 0) throw new Error('The packages could not be installed. The Output view says why.');
    }
    const version = (JSON.parse(lock) as { packages: Record<string, { version: string }> }).packages['node_modules/esbuild']?.version;
    if (isAngular(files) && version) {
      const path = `${DIR}/node_modules/esbuild/lib/main.js`;
      const patched = runInProcess(await vivari!.fs.readFile(path, 'utf-8'), version);
      if (!patched) throw new Error(`esbuild ${version}, which this Angular version builds with, does not run in the browser yet.`);
      await vivari!.fs.writeFile(path, patched);
    }
    installed = lock;
  }
  say({ phase: 'starting' });
  server = await run(['node', ...startCommand(files)], 'server');
  const mine = server;
  void mine.exit.then((code) => mine === server && say({ phase: 'failed', text: `The dev server stopped (${code}). The Output view says why.` }));
}

async function write(put: Files): Promise<void> {
  for (const [path, content] of Object.entries(put)) {
    if (path === 'package.json' || path === 'package-lock.json') continue; // start() writes its own.
    await vivari!.fs.writeFile(`${DIR}/${path}`, fileForBrowser(path, content, script));
  }
}

async function open(message: { files: Files; script: string }): Promise<void> {
  ({ files, script } = message);
  if (!vivari) {
    say({ phase: 'booting' });
    vivari = await Vivari.boot({ timeout: 60_000 });
    vivari.on('error', failed);
    vivari.on('server-ready', (port) => {
      if (port !== PORT) return;
      vivari!.attachPreview(frame);
      frame.src = vivari!.previewUrl(PORT);
      say({ phase: 'ready' });
    });
    // The site is served under its port's path, which Angular and Vite are told: it is not to be cut off.
    vivari.internal.setKeepPrefixPorts([PORT]);
    // The last session's files may be here still.
    if (await vivari.fs.exists(`${DIR}/package.json`)) {
      for (const name of await vivari.fs.readdir(DIR)) if (name !== 'node_modules') await vivari.fs.rm(`${DIR}/${name}`);
    }
  }
  await write(files);
  await start();
}

addEventListener('message', (event: MessageEvent<FromConsole & { __dcms?: string }>) => {
  const { data } = event;
  // The site to the console and back: its API calls, console messages and where it is.
  if (event.source === frame.contentWindow) {
    if (data?.__dcms) parent.postMessage(data, '*');
    return;
  }
  if (event.source !== parent || !data) return;
  if (data.__dcms) {
    frame.contentWindow?.postMessage(data, location.origin);
    return;
  }
  if (data.dcms === 'files') void next(() => open(data));
  else if (data.dcms === 'reload') frame.contentWindow?.location.reload();
  else if (data.dcms === 'change') {
    void next(async () => {
      files = { ...files, ...data.put };
      for (const path of data.remove) {
        delete files[path];
        await vivari!.fs.rm(`${DIR}/${path}`);
      }
      await write(data.put);
      if ([...Object.keys(data.put), ...data.remove].some(needsRestart)) await start();
    });
  }
});

say({ phase: 'waiting', isolated: crossOriginIsolated });
