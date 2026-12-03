# ADR 0041: Functions run in a gVisor sandbox per tenant environment — C# on .NET itself

**Status:** accepted (2026-12-02) · kanban epic #680, item #684 (SR4, children #686–#693) ·
supersedes the runtime of [0030](0030-csharp-functions.md); extends [0029](0029-functions.md) and [0040](0040-sandbox-runner.md)

## Context

Until SR4, every tenant's functions ran inside the one shared script-runner container:
- **TypeScript:** a permission-less Deno process per run.
- **C#:** .NET's *browser* WebAssembly runtime (Mono) booted inside such a Deno (ADR 0030), kept warm per deployment (#607).

The boundary was Deno's permission system, in a container every tenant shared. C# paid for it:
- It ran an interpreter-grade Mono on Wasm, with 0.6–1.2 s per run on dev and 4 s when four booted together.
- It had a curated BCL sized to Deno's memory.
- It had one thread.
- Packages that need what the browser lacks could not run.

The user's requirement (2026-12-02): C# "as good as native" with no uncertainty, compiled at deploy and kept warm; only C# and TypeScript.

### What was ruled out

| Option | Why not |
| --- | --- |
| C# on .NET's WASI runtime (Mono `wasi-experimental`) | Works (spiked: ~260 ms cold), but has no successor after .NET 10 and needs internal APIs pumped by reflection. |
| C# as a NativeAOT Wasm component (componentize-dotnet) | Preview tooling. Native AOT drops reflection-based `System.Text.Json` and `Assembly.Load`, and puts NuGet packages and error line numbers at risk. |
| CoreCLR on Wasm | Not before .NET 12. |
| TypeScript as a StarlingMonkey component | No `Intl`, and a second runtime infrastructure beside the C# one. |
| One sandbox per deployment | Memory on a 7.6 GB host. |

## Decision

### The sandbox is the boundary, not the runtime

Each **tenant environment** gets one long-lived container started by sandbox-runner (ADR 0040's runner, a second profile):
- `--network none`, `--read-only` with a 256 MB `noexec` tmpfs, `--cap-drop ALL`, `no-new-privileges`, a non-root user;
- 768 MB, 2 CPUs (with one, a page's four cold workers started one after another: 7-8 s on dev), 256 pids;
- `--runtime runsc-fn` where the host has it.

Its one mount is its own directory of the volume `dcms-fn-sockets`, mounted with `volume-subpath`. Inside, the **sandbox agent** (`src/Functions/Dcms.Functions.Sandbox`) listens on `/run/dcms/agent.sock` and runs each run in a process of its own:
- **C#:** the **C# worker** (`src/Functions/Dcms.Functions.Worker`), .NET itself (CoreCLR, ReadyToRun). It loads the deployment's assembly, PDB and packages into one `AssemblyLoadContext`, with full reflection, real threads, `file:line` stack traces, and `DOTNET_GCHeapHardLimit` set to the run's heap (past it, `OutOfMemoryException` is a `limit`).
- **TypeScript:** Deno with `session-harness.js` and no `--allow-*` flag, as before, now kept warm per deployment too (module state survives between that deployment's runs).

The build's **describe pass** (importing each TypeScript function to read its `defineFunction`, which runs the module's top-level code) goes to the same agent: the plugin's build request names the sandbox, and script-runner no longer runs tenant code in its own container. A host call at load time is refused at once.

Every process starts under `Confined` (choom, prlimit), kept warm per deployment (#607), and is retired when idle, when busy while idle, or after 500 runs. "Busy while idle" is a rate: more than half a CPU over a second or more. ADR 0030's 200 ms in total retired every few runs on dev, because the runtime itself recompiles hot code in a burst of ~200 ms a couple of seconds after a run; each retirement cost the next calls a cold start of seconds.

A deployment's extra warm processes end after 5 idle minutes, but the one used last, and its code, stay for the app instance's **Keep warm** (`keepWarmMinutes` in the Functions app's settings: 5–1440, default 15), so a page after a pause finds it warm. FunctionRunner sends it with each run as `keepSeconds`; the agent clamps it and exits only when every deployment's keep has run out and it has been idle 15 minutes. `--rm` removes its container; the next run starts another. At start-up sandbox-runner removes sandboxes still on an older image or runtime, so a deploy (or a host given `runsc-fn`) replaces them.

The agent also keeps one C# process started and waiting for code (the spare): a cold run takes it, and another starts once that run ends (started at once, it competed with the run for the CPU). The spare gives its slot to any run that needs one.

**Started before the first call.** A cold sandbox answered its first call in ~3 s. jobs-worker's `SandboxWarmer` sends a `load` start (code loaded, nothing run, the process kept) for the live deployment of every app instance called in the last 6 hours when it starts (a platform deploy restarts it and replaces every sandbox), and for every deployment activated since its last look (30 s). C# loads the deployment's one assembly; TypeScript, one bundle (its first HTTP function), whose module top level runs as on any first call and may make no host calls. Warming twice is harmless, so replicas need no coordination. The agent creates the sandbox's egress authority in-process in the background, not as a second .NET process before the first worker; a worker waits for it only on its first HTTPS request.

### script-runner routes and holds every budget

`FunctionSession` connects to the tenant environment's agent and relays. The start message names the sandbox (`{tenant:N}-{environment:N}`, sent by `FunctionRunner`).

If the socket answers nobody:
1. It makes the sandbox's directory in the volume.
2. It asks sandbox-runner (`PUT /function-sandboxes/{key}`).
3. It retries the connect while the agent binds.

**A socket is trusted only for who answers on it.** The sandbox's code can write its socket directory, so it could replace `agent.sock` with a link to another sandbox's, landing its own runs beside another tenant's warm processes. So every connection starts with the agent's `{"type":"hello","sandbox"}`. That key is given by sandbox-runner (`DCMS_SANDBOX_KEY`) and is the agent's only identity, and script-runner sends nothing to an agent that names another sandbox (`SandboxIdentityTests`). A sandbox cannot touch another's directory, so it cannot impersonate one.

It keeps every budget: wall time, host calls, I/O bytes, log, result, line size. Breaking one closes the connection, and the agent kills the run. The sandbox decides only its own memory.

The agent protocol is the old JSON lines plus one handshake:
- `start` carries a `codeHash`. FunctionRunner computes it once per deployment and sends **no code**.
- An agent without that code answers `need`. script-runner passes it on to FunctionRunner, which answers once with the code it already caches, relayed to the agent.
- **Code is bytes, not base64 in JSON** (`CodeParts`): one line `{"type":"code","parts":{"assembly":n,"pdb":n,"packages":[n]}}` (TypeScript: `{"bundle":n}`), then the parts' raw bytes, as one binary WebSocket message. script-runner checks the sizes add up and passes it on untouched; the agent keeps the bytes and gives each new process its start line with the sizes, then the bytes. hr-system's 7.4 MB of JSON is 5.6 MB, and no hop parses or base64-decodes megabytes. script-runner still takes code in JSON (tests, and a caller not yet updated while a deploy rolls).
- `need` is honoured only as the run's first message, and only once: a C# function can write raw lines to its own stdout, and a forged `need` would otherwise have megabytes of code sent again per line.

Before this, every call carried the whole deployment (hr-system: a multi-megabyte base64 assembly), which admin-api framed and script-runner parsed and hashed per call; a warm run with no host calls took 52–126 ms end to end on dev.

Where there is no sandbox-runner (the integration tests, a dev box: `ScriptRunner:Sandboxes=local`), script-runner hosts the same agent in-process on a temp socket. Only the container around it is missing.

### C# is compiled ahead of time at deploy

After dcms-csc, the build runs **crossgen2** (ReadyToRun) over the deployment's assembly and each NuGet package, for the sandbox's runtime. It is confined like dcms-csc, and reads IL without running any of it.
- The image keeps its IL and metadata. The runtime JIT-compiles only what the native code does not cover (generic instantiations over other assemblies' types, mostly), and falls back to the JIT entirely if the runtime has moved on.
- An assembly crossgen2 cannot compile, or one over the size cap, stays IL. That is never a build failure.
- crossgen2 comes from NuGet restore of script-runner (`PackageDownload`, the SDK's own runtime version): the build output gets the build machine's (tests), a publish gets musl's (the image). Only the x64 JIT is copied, about 14.5 MB.
- **Native code is used only when an assembly is loaded from a path.** From a stream (as the worker did before), every method is JIT-compiled again. So the worker writes each assembly once under `/tmp/dcms-code/<codeHash>/` and loads it from there, with its PDB beside it for line numbers. The tmpfs is `noexec`, which ReadyToRun does not need (tested in the sandbox image).

Measured on a 300-method assembly in the sandbox image: 307 methods JIT-compiled and 33 ms for the first call as IL, 6 and 8 ms as ReadyToRun.

The planned `functions.artifacts` table was dropped. It was meant to keep large rows off the per-call path, which the per-deployment cache (`RunTargets`) and code-by-hash already do: a deployment row is read once per admin-api process.

### Egress for any HttpClient

The sandbox has no network, so every request must become the run's `http.fetch` host call, which keeps `uses.egress` and secret refs working.
- **`ctx.Http.Client`:** uses `BrokerHandler`, which sends that call directly.
- **Every other `HttpClient`** (tenant code and NuGet packages alike): goes through `HttpClient.DefaultProxy`, a forward proxy on loopback in the worker (`EgressProxy`).
  - Plain HTTP is forwarded.
  - HTTPS `CONNECT` is TLS-terminated with a certificate minted per host, under an authority the agent writes once per sandbox, in the background at start-up, and the worker trusts (`SSL_CERT_FILE`).
  - A refusal answers 502 with the reason.
  - A raw socket fails, as there is no network.

### gVisor needs its own runtime for sockets

gVisor keeps a socket bound inside the sandbox in its own kernel, so script-runner could not see it (tested on vps1). `infra/host/install-gvisor.sh` therefore also registers **`runsc-fn`**: runsc with `--host-uds=create`. Site builds keep plain `runsc`. The deploy exports `DCMS_FN_RUNTIME=runsc-fn` when the host has it, and otherwise warns: sandboxes then run on runc, with everything above except gVisor's kernel.

### Shipping

`functions-sandbox` is an image built in the one-compile .NET job. `resolve-digests.sh` writes its digest into sandbox-runner's environment in the images overlay, so a release, its rollback and a re-apply always pair the runner with its sandbox image. The deploy pulls it, keeps it through `free_disk`, and fails if it is missing.

### Measured on vps1 (2026-12-02, hr-system's 2.2 MB, 143-function assembly)

| | gVisor | runc |
| --- | --- | --- |
| Cold: container, .NET, load, first run | 1.05–1.16 s | 1.4 s (agent path: 0.57 s first run) |
| Warm run, median | 0.84–0.98 ms | 0.67–0.82 ms over the agent socket |
| Memory: agent + one warm worker | ~66 MB (worker alone) | 90 MB |

The baseline was 0.6–1.2 s per run.

### Measured on dev end to end (2026-12-03, through content-api, `runsc-fn`)

hr-system's `sec/whistle-status` over HTTP, before and after code-by-hash (same deployment, IL):

| | before | after |
| --- | --- | --- |
| Serial warm call | 82–124 ms | 48–102 ms |
| 40 parallel calls, first burst | median 2.13 s, p95 3.98 s | median 0.65 s, p95 4.26 s |
| 40 parallel calls, second burst | median 0.68 s | median 0.31 s |
| Sandbox memory | 292 MB | 286 MB |

The function itself takes 9–26 ms of that inside the sandbox (`functions.runs`). A warm call of an
empty function takes ~40 ms end to end, which is the platform's path to the sandbox, not the runtime.
The first burst's tail is the sandbox starting four workers at once on one CPU.

ReadyToRun at deploy, test1 (a probe of 150 tenant methods): 0 methods JIT-compiled on the cold
call, 0.15 ms for all 150, 0.008 ms warm. The deployment's assembly grows from 637 KB (IL) to
1.38 MB. The live probes return no `Deno` or `process` in TypeScript, a 502 refusal for
`169.254.169.254` from both languages, the image's own `/etc/passwd`, and only the variables the
sandbox sets. An idle sandbox exits after 15 minutes.

Two traps were found on the way:
- **The thread pool.** A worker that read stdin on the thread pool stalled ~500 ms every ~85 runs in a 1-CPU sandbox, because the pool starts with one thread. It now reads on the main thread.
- **Pyroscope.** The profiler in script-runner's image adds 400 ms and 50 MB per .NET process, so the sandbox image has none.

## Consequences

- **C# functions are ordinary .NET:**
  - threads, `Thread.Sleep`, sync-over-async, reflection-based JSON;
  - packages that use `HttpClient` their own way (Stripe.net's client);
  - real stack traces.

  The curated BCL is still the compile contract (`CuratedAssemblies.txt`); widening it is a separate decision.
- **What a function can reach is its sandbox, not a permission flag.** That is no network, the image's read-only files and its tmpfs, its own tenant environment's processes, and nothing of another tenant's. The live probes (`/etc/passwd` is the image's, `169.254.169.254` is refused by the broker, no socket connects out) are run on vps1 under `runsc-fn`. CI asserts the container profile (`SandboxRunnerTests`), because the CI daemon has no gVisor.
- **Warm state stays inside a tenant environment's sandbox.** Kept processes are still per deployment and per code hash.
- **The Mono-in-Deno path is gone.** `Dcms.Functions.WasmHost` and `dotnet-harness.js` are deleted; the curated list is `src/Functions/CuratedAssemblies.txt`. Tenant assemblies are compiled ahead of time at deploy (above).
- **The Kubernetes mapping (ADR 0040's SR5):**
  - A sandbox is a Pod with `runtimeClassName: gvisor`, PSA `restricted`.
  - The socket becomes TCP with a NetworkPolicy: ingress from script-runner only, no egress.
  - The agent protocol is a byte stream, so only the transport changes.
- **Hosts need a step:** run `sudo infra/host/install-gvisor.sh` once more on each host, for `runsc-fn`.
