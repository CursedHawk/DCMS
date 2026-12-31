import type { Vivari as VivariClass, VivariProcess } from '@vivari/core';
import { install } from './install';
import { digest, isKept, keep, KEPT_AT, nameOf } from './kept';
import { BASE, fileForBrowser, needsRestart, packagesForBrowser, PORT, SERVE_AT, startCommand, type Files, type Published } from './prepare';
import { SERVE } from './serve';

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
  | { dcms: 'built'; ok: boolean }
  | { dcms: 'reload' };

const DIR = '/site';
const frame = document.getElementById('site') as HTMLIFrameElement;
const say = (message: Record<string, unknown>) => parent.postMessage({ dcms: 'runner', ...message }, '*');
/** How far the start is, unless there is a page to look at meanwhile. */
const progress = (phase: string) => shows !== 'kept' && say({ phase });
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
    for await (const text of process.output) {
      say({ phase, output: text });
      if (text.includes('Watching for file changes')) watches();
      if (text.includes('Changes detected')) early = undefined;
      if (/sent to client/.test(text) && shows === 'live' && opening) goLive();
    }
  })();
  return process;
}

/** Raised when src/install.ts makes something else of the same lockfile. */
const FORMAT = 1;
let installed = '';
/** The packages of the first start, on their way while Vivari boots. */
let ahead: ReturnType<typeof packages> | undefined;
/** What was made of the packages: the loader's rewrites (scripts/patch.mjs) and what Angular bundled. */
const MADE = ['/home/user/.cache/modules', `${DIR}/.angular`];

/** node_modules as package-lock.json has it: what this browser kept of the last time, or downloaded now. */
async function packages(): Promise<{ archive: ArrayBuffer; fresh: boolean }> {
  const key = `/packages/${FORMAT}-${await digest(String(files['package-lock.json']))}`;
  const kept = await caches.open('packages');
  const found = await kept.match(key);
  if (found) return { archive: await found.arrayBuffer(), fresh: false };
  let said = 0;
  const { buffer } = await install(await packagesForBrowser(files, published), (done, of) => {
    if (Date.now() - said < 1000 && done < of) return;
    said = Date.now();
    say({ phase: 'packages', output: `${done} of ${of} packages\n` });
  });
  const archive = buffer as ArrayBuffer;
  const copy = new Response(archive.slice(0));
  // Without room for it the next opening downloads again.
  void Promise.all((await kept.keys()).map((old) => kept.delete(old))).then(() => kept.put(key, copy)).catch(() => undefined);
  return { archive, fresh: true };
}

/** What the frame shows: nothing yet, the page as it was last built (src/kept.ts), or the running server's. */
let shows: 'nothing' | 'kept' | 'live' = 'nothing';
let ready = false;
/** Counts the changes, so that nothing is kept that one of them has overtaken. */
let edition = 0;
let quiet = 0;

/**
 * Files changed since the server started and before it is known to watch them. `ng serve` begins to watch after
 * its first build and does not see what changed during it, so those are written again then.
 */
let early: Set<string> | undefined;

/**
 * Said by `ng serve`, after a first build with errors too. Its watcher first reads the folders and takes what it
 * finds for the state it starts from, which takes longer on a busy machine: written until it notices.
 */
function watches(): void {
  const mine = early;
  const tries = [500, 1500, 4000, 9000];
  for (const after of tries) {
    window.setTimeout(() => {
      void next(async () => {
        if (!mine || mine !== early) return;
        if (after === tries.at(-1)) early = undefined;
        await write(Object.fromEntries([...mine].filter((path) => path in files).map((path) => [path, files[path]])));
      });
    }, after);
  }
}

/**
 * The running server's page is on its way in. `ng serve` sends a page only what changed, and one that has not
 * loaded all of itself yet misses that: it is opened again instead.
 */
let opening = false;
let opened = 0;
frame.addEventListener('load', () => {
  clearTimeout(opened);
  if (shows === 'live') opened = window.setTimeout(() => (opening = false), 3000);
});

function goLive(): void {
  // Where the visitor is in the page before this one, if there is one.
  const route = frame.contentWindow!.location.pathname.slice(BASE.length - 1) || '/';
  shows = 'live';
  opening = true;
  clearTimeout(opened);
  vivari!.attachPreview(frame);
  frame.src = vivari!.previewUrl(PORT, route);
  say({ phase: 'ready' });
}

/** Once nothing has happened for a while after a build without errors. */
function keepSoon(ok: boolean): void {
  clearTimeout(quiet);
  if (!ok) return;
  const mine = edition;
  quiet = window.setTimeout(async () => {
    const name = await nameOf(files, script);
    const loaded = frame.contentWindow?.performance.getEntriesByType('resource').map((entry) => entry.name).filter((href) => !/[?&]t=\d/.test(href)) ?? [];
    if (ready && mine === edition && !(await isKept(name))) await keep(name, loaded, () => mine === edition).catch(() => undefined);
  }, 3000);
}

async function start(): Promise<void> {
  server?.kill();
  server = undefined;
  ready = false;
  early = new Set();
  progress('packages');
  const lock = String(files['package-lock.json']);
  if (installed !== lock) {
    const { archive, fresh } = await (ahead ?? packages());
    ahead = undefined;
    if (fresh) for (const path of MADE) await vivari!.fs.rm(path);
    await vivari!.fs.mkdir(MADE[0]);
    if (installed) await vivari!.fs.rm(`${DIR}/node_modules`);
    await vivari!.restore(archive, { mountPoint: DIR });
    installed = lock;
  }
  progress('starting');
  server = await run(['node', ...startCommand(files)], 'server');
  const mine = server;
  void mine.exit.then((code) => mine === server && say({ phase: 'failed', text: `The dev server stopped (${code}). The Output view says why.` }));
}

async function write(put: Files): Promise<void> {
  for (const [path, content] of Object.entries(put)) {
    await vivari!.fs.writeFile(`${DIR}/${path}`, fileForBrowser(path, content, script));
  }
}

async function open(message: { files: Files; script: string }): Promise<void> {
  ({ files, script } = message);
  if (!vivari) {
    if (await isKept(await nameOf(files, script))) {
      shows = 'kept';
      frame.src = KEPT_AT;
      say({ phase: 'ready' });
    }
    progress('booting');
    ahead = packages();
    ahead.catch(() => undefined); // start() waits for it, and says what went wrong.
    vivari = await Vivari.boot({ timeout: 60_000, compress: false, depCache: false });
    vivari.on('error', failed);
    vivari.on('server-ready', (port) => {
      if (port !== PORT) return;
      ready = true;
      if (shows !== 'kept') goLive();
    });
    // The site is served under its port's path, which Angular and Vite are told: it is not to be cut off.
    vivari.internal.setKeepPrefixPorts([PORT]);
    // The last session's files may be here still. What Angular built from the packages is of use again.
    await vivari.fs.writeFile(SERVE_AT, SERVE);
    if (await vivari.fs.exists(`${DIR}/package.json`)) {
      for (const name of await vivari.fs.readdir(DIR)) if (name !== '.angular') await vivari.fs.rm(`${DIR}/${name}`);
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
  else if (data.dcms === 'built') keepSoon(data.ok);
  else if (data.dcms === 'reload') {
    if (shows === 'kept' && ready) goLive();
    else frame.contentWindow?.location.reload();
  } else if (data.dcms === 'change') {
    edition++;
    void next(async () => {
      files = { ...files, ...data.put };
      for (const path of data.remove) {
        delete files[path];
        await vivari!.fs.rm(`${DIR}/${path}`);
      }
      await write(data.put);
      for (const path of Object.keys(data.put)) early?.add(path);
      const again = [...Object.keys(data.put), ...data.remove].some(needsRestart);
      if (shows === 'kept') {
        shows = 'nothing'; // It is of before the change.
        if (ready && !again) goLive();
        else say({ phase: 'starting' });
      }
      if (again) await start();
    });
  }
});

say({ phase: 'waiting', isolated: crossOriginIsolated });
