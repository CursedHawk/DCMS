// The only file a function's Deno process loads from disk (ADR 0029). The code arrives on stdin
// and is imported from a data: URL, so every import it makes is permission-checked and it can
// read no file, this one included. stdin stays open: the function reaches DCMS only by host
// calls, each a line on stdout relayed to the caller's broker, answered by a line on stdin. A
// start with "serve": true leaves the process up for the next start of the same deployment's
// code (ADR 0041), which may leave the bundle out.
//
// stdin:  {"type":"start","mode":"run"|"describe","bundle":"...","input":...,"context":{...},"serve":bool}
//         then {"type":"reply","id":n,"ok":true,"result":...} | {"type":"reply","id":n,"ok":false,"error":"..."}
// stdout: {"type":"call","id":n,"op":"...","args":...} | {"type":"log","level":"...","message":"..."}
//         and last {"type":"done","ok":true,"result":...} | {"type":"done","ok":false,"error":"..."}
//
// The function itself could write to stdout too; that changes nothing it could not do anyway:
// a forged call is checked like any other, a forged result is its own.

// What the harness needs of Deno, kept before the function can see it: afterwards there is no
// Deno (and no Node `process`) at all. Nothing in them would work without a permission anyway;
// gone, a function sees what its types say it has (webworker + ES), not a namespace that throws.
const { stdout, stdin, exit } = Deno;
delete globalThis.Deno;
delete globalThis.process;

const encoder = new TextEncoder();
const write = (message) => {
  const bytes = encoder.encode(JSON.stringify(message) + "\n");
  let offset = 0;
  while (offset < bytes.length) {
    offset += stdout.writeSync(bytes.subarray(offset));
  }
};

// Between a run's done line and the next start, a kept process has no run (ADR 0041): what code
// left running gets no log and no host calls (the agent also retires a process busy while idle).
let running = false;

const format = (args) =>
  args.map((a) => (typeof a === "string" ? a : (() => { try { return JSON.stringify(a); } catch { return String(a); } })())).join(" ");
for (const level of ["log", "info", "debug", "warn", "error"]) {
  console[level] = (...args) => running && write({ type: "log", level, message: format(args) });
}
for (const level of ["table", "dir", "trace"]) {
  console[level] = (...args) => running && write({ type: "log", level: "log", message: format(args) });
}

// stdin as lines and raw bytes: a start line can be followed by its bundle's bytes (ADR 0041).
const input = stdin.readable.getReader();
const textDecoder = new TextDecoder();
let unread = new Uint8Array(0);

async function readLine() {
  while (true) {
    const newline = unread.indexOf(10);
    if (newline >= 0) {
      const line = textDecoder.decode(unread.subarray(0, newline));
      unread = unread.subarray(newline + 1);
      return line;
    }
    const { value, done } = await input.read();
    if (done) return null;
    const joined = new Uint8Array(unread.length + value.length);
    joined.set(unread);
    joined.set(value, unread.length);
    unread = joined;
  }
}

// Into one buffer as the chunks come: a bundle with packages is megabytes.
async function readBytes(count) {
  const bytes = new Uint8Array(count);
  let filled = Math.min(count, unread.length);
  bytes.set(unread.subarray(0, filled));
  unread = unread.subarray(filled);
  while (filled < count) {
    const { value, done } = await input.read();
    if (done) return null;
    const take = Math.min(value.length, count - filled);
    bytes.set(value.subarray(0, take), filled);
    filled += take;
    if (take < value.length) unread = value.subarray(take);
  }
  return bytes;
}

const pending = new Map();
let nextId = 0;

// What @dcms/functions' runtime calls. Every op is checked by the host; nothing here is trusted.
globalThis.__dcms = {
  call(op, args) {
    if (!running) return Promise.reject(new Error("The run is over."));
    const id = ++nextId;
    return new Promise((resolve, reject) => {
      pending.set(id, { resolve, reject });
      write({ type: "call", id, op, args: args === undefined ? null : args });
    });
  },
};

// fetch, as the web has it, through the broker: the same http.fetch host call ctx.http.fetch
// makes, so only the hosts in uses.egress answer. A library written against fetch works as is.
// Request does the work of reading every kind of body (text, bytes, Blob, URLSearchParams,
// FormData) and its content type.
const NULL_BODY = new Set([101, 103, 204, 205, 304]);
globalThis.fetch = async (input, init) => {
  const request = new Request(input, init);
  const bytes = request.body === null ? null : new Uint8Array(await request.arrayBuffer());
  const timeoutMs = init?.timeoutMs;
  const r = await globalThis.__dcms.call("http.fetch", {
    url: request.url,
    method: request.method,
    headers: Object.fromEntries(request.headers),
    bodyBase64: bytes === null ? null : bytes.toBase64(),
    redirect: request.redirect,
    timeoutMs: typeof timeoutMs === "number" ? timeoutMs : null,
    raw: true,
  });
  const body = NULL_BODY.has(r.status) ? null : Uint8Array.fromBase64(r.bodyBase64 ?? "");
  const response = new Response(body, { status: r.status, headers: r.headers });
  // Where it ended up after redirects, as a fetch says; a secret in it reads as its ref.
  Object.defineProperty(response, "url", { value: r.url ?? "" });
  return response;
};

const RUN = Symbol.for("dcms.run");
// The error and the function's own frames: "function:12:5" is a line and column of its bundle,
// which the caller maps back to the repository's file (workbench W3). A frame anywhere else
// (this file, Deno's internals) says nothing about the function and is left out.
const scrub = (e) => {
  // A compile error names the module by its data: URL — the whole bundle, base64-encoded. A
  // stack frame names it too, shortened by Deno with "......" in the middle.
  const text = String(e instanceof Error ? (e.stack ?? e.message) : e)
    .replace(/data:application\/javascript;base64,[A-Za-z0-9+/=.]+/g, "function");
  const [first, ...rest] = text.split("\n");
  return [first, ...rest.filter((line) => line.includes("function:")).slice(0, 10)].join("\n");
};

// A kept process (ADR 0041) gets the bundle with its first start only: later ones run the module
// it imported, its state and all, which is the point of keeping it warm.
let loaded;

async function run(start) {
  running = true;
  try {
    // toBase64, not a binary string: with packages a bundle is megabytes (ADR 0031).
    if (start.bundleBytes) {
      loaded = import("data:application/javascript;base64," + start.bundleBytes.toBase64());
    } else if (typeof start.bundle === "string") {
      loaded = import("data:application/javascript;base64," + encoder.encode(start.bundle).toBase64());
    }
    if (!loaded) throw new Error("No bundle was loaded.");
    const definition = (await loaded).default;
    if (!definition || typeof definition[RUN] !== "function") {
      throw new Error("A function's file must `export default defineFunction({ ... })` from \"@dcms/functions\". Every .ts in functions/ is a function: shared code goes outside it, in lib/ for example.");
    }
    if (start.mode === "describe") {
      // Everything but the handler: what it is triggered by, who may call it, what it uses.
      write({ type: "done", ok: true, result: JSON.parse(JSON.stringify(definition)) });
    } else if (start.mode === "load") {
      // Loaded ahead of its first call (ADR 0041): imported, and the handler not run.
      write({ type: "done", ok: true, result: null });
    } else {
      const result = await definition[RUN](start.input ?? null, start.context ?? {});
      write({ type: "done", ok: true, result: result === undefined ? null : result });
    }
  } catch (e) {
    write({ type: "done", ok: false, error: scrub(e) });
  }
  running = false;
  // Calls still waiting belong to the run that ended: refuse them rather than answer them later.
  for (const [id, waiting] of pending) {
    pending.delete(id);
    waiting.reject(new Error("The run is over."));
  }
  // Pending host calls and timers must not keep a finished function alive.
  if (!start.serve) exit(0);
}

let current = Promise.resolve();
for (let line; (line = await readLine()) !== null;) {
  if (line.trim() === "") continue;
  const message = JSON.parse(line);
  if (message.type === "start") {
    // Its bundle's bytes follow its line, when it names their size.
    if (message.code && Number.isInteger(message.code.bundle)) {
      message.bundleBytes = await readBytes(message.code.bundle);
      if (!message.bundleBytes) break;
    }
    // Not awaited: its host calls' replies arrive on this same stream.
    current = run(message);
    continue;
  }
  const waiting = pending.get(message.id);
  if (message.type !== "reply" || !waiting) continue;
  pending.delete(message.id);
  if (message.ok) waiting.resolve(message.result === undefined ? null : message.result);
  else waiting.reject(new Error(message.error ?? "The host refused the call."));
}
// The caller closed stdin: nothing more will come, but a run that needs no replies (describe,
// the build's one-shot start) still finishes.
await current;
exit(0);
