/**
 * esbuild's Node library talks to its program over a pipe, which stalls under Vivari while Angular's
 * compiler is at work. This has it run the same program, as WebAssembly, in its own process.
 *
 * From Vivari's scripts/spike-angular.mjs (MIT, © Duc Trung Mai), for any esbuild version whose code
 * around it is the same.
 */
const FROM = (version: string) => `  let [command, args] = esbuildCommandAndArgs();
  let child = child_process.spawn(command, args.concat(\`--service=\${"${version}"}\`, "--ping"), {
    windowsHide: true,
    stdio: ["pipe", "pipe", "inherit"],
    cwd: defaultWD
  });
  let { readFromStdout, afterClose, service } = createChannel({
    writeToStdin(bytes) {
      child.stdin.write(bytes, (err) => {
        if (err) afterClose(err);
      });
    },
    readFileSync: fs2.readFileSync,
    isSync: false,
    hasFS: true,
    esbuild: node_exports
  });
  child.stdin.on("error", afterClose);
  child.on("error", afterClose);
  const stdin = child.stdin;
  const stdout = child.stdout;
  stdout.on("data", readFromStdout);
  stdout.on("end", afterClose);
  stopService = () => {
    stdin.destroy();
    stdout.destroy();
    child.kill();
    initializeWasCalled = false;
    longLivedService = void 0;
    stopService = void 0;
  };
  let refCount = 0;
  child.unref();
  if (stdin.unref) {
    stdin.unref();
  }
  if (stdout.unref) {
    stdout.unref();
  }
  const refs = {
    ref() {
      if (++refCount === 1) child.ref();
    },
    unref() {
      if (--refCount === 0) child.unref();
    }
  };`;

const TO = (version: string) => `  // [Vivari] in-process esbuild service (no child spawn).
  require(path2.join(__dirname, "..", "wasm_exec.js"));
  const __ocWasmBytes = fs2.readFileSync(path2.join(__dirname, "..", "esbuild.wasm"));
  let __ocStdin = [];
  let __ocStdinPos = 0;
  let __ocResume = null;
  let __ocReadFromStdout = null;
  const __ocRealFs = fs2;
  const __ocFs = Object.create(__ocRealFs);
  __ocFs.writeSync = (fd, buf) => {
    if (fd === 1) { __ocReadFromStdout(buf.slice()); return buf.length; }
    if (fd === 2) { try { process.stderr.write(buf.slice()); } catch {} return buf.length; }
    return __ocRealFs.writeSync(fd, buf);
  };
  __ocFs.write = (fd, buf, offset, length, position, callback) => {
    if (fd === 1 || fd === 2) {
      const slice = (offset === 0 && length === buf.length) ? buf : buf.subarray(offset, offset + length);
      const n = __ocFs.writeSync(fd, slice);
      const cb = typeof position === "function" ? position : callback;
      if (typeof cb === "function") cb(null, n);
      return;
    }
    return __ocRealFs.write(fd, buf, offset, length, position, callback);
  };
  __ocFs.read = (fd, buffer, offset, length, position, callback) => {
    if (fd === 0) {
      if (__ocStdin.length === 0) {
        __ocResume = () => __ocFs.read(fd, buffer, offset, length, position, callback);
        return;
      }
      const first = __ocStdin[0];
      const count = Math.max(0, Math.min(length, first.length - __ocStdinPos));
      buffer.set(first.subarray(__ocStdinPos, __ocStdinPos + count), offset);
      __ocStdinPos += count;
      if (__ocStdinPos === first.length) { __ocStdin.shift(); __ocStdinPos = 0; }
      callback(null, count);
      return;
    }
    return __ocRealFs.read(fd, buffer, offset, length, position, callback);
  };
  globalThis.fs = __ocFs;
  const __ocGo = new globalThis.Go();
  __ocGo.argv = ["node", \`--service=\${"${version}"}\`];
  __ocGo.env = Object.assign({ TMPDIR: os2.tmpdir() }, process.env);
  let { readFromStdout, afterClose, service } = createChannel({
    writeToStdin(bytes) {
      __ocStdin.push(bytes);
      if (__ocResume) {
        const r = __ocResume;
        __ocResume = null;
        queueMicrotask(r);
      }
    },
    readFileSync: fs2.readFileSync,
    isSync: false,
    hasFS: true,
    esbuild: node_exports
  });
  __ocReadFromStdout = readFromStdout;
  __ocGo.exit = (code) => { afterClose(code ? new Error("esbuild service exited with code " + code) : null); };
  WebAssembly.instantiate(__ocWasmBytes, __ocGo.importObject).then(
    (result) => { __ocGo.run(result.instance); },
    (err) => { afterClose(err); }
  );
  let __ocRefCount = 0;
  let __ocRefTimer = null;
  stopService = () => {
    try { for (const t of __ocGo._scheduledTimeouts.values()) clearTimeout(t); } catch {}
    if (__ocRefTimer) { clearInterval(__ocRefTimer); __ocRefTimer = null; }
    initializeWasCalled = false;
    longLivedService = void 0;
    stopService = void 0;
  };
  const refs = {
    ref() { if (++__ocRefCount === 1) __ocRefTimer = setInterval(() => {}, 1 << 30); },
    unref() { if (--__ocRefCount === 0 && __ocRefTimer) { clearInterval(__ocRefTimer); __ocRefTimer = null; } },
  };`;

/** `node_modules/esbuild/lib/main.js` patched, or null when this version is written another way. */
export function runInProcess(source: string, version: string): string | null {
  return source.includes(FROM(version)) ? source.replace(FROM(version), () => TO(version)) : null;
}
