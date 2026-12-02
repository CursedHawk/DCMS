# ADR 0040: sandbox-runner — one service holds the container runtime, behind a backend seam

**Status:** accepted (2026-12-02) · kanban epic #680 (SR1–SR3 done, SR5 seam done; the Kubernetes
backend waits for a cluster)

## Context

Mode B site builds are untrusted code. Until December 2026 site-builder launched each build phase
with `docker run` through tecnativa/docker-socket-proxy, with `CONTAINERS`, `IMAGES` and `POST`
on. That API creates any container — a privileged one that mounts the host's `/` included — so a
compromised site-builder was root on the host, whatever the build containers themselves looked
like. The build tree reached the sandbox through a host bind mount
(`DCMS_BUILD_WORK_HOST_ROOT`), which tied the builder to a host path and needed cross-uid
workarounds (a 0777 work dir, a umask-0 entrypoint). The platform is also meant to move to
Kubernetes, where neither a Docker socket nor a shared host path exists.

## Decision

### gVisor where the host has it (SR1)

`infra/host/install-gvisor.sh` (run once with sudo) registers `runsc` with Docker.
`scripts/deploy.sh` exports `DCMS_BUILD_RUNTIME=runsc` when `docker info` lists it, and warns
otherwise. Every build container then runs on gVisor's user-space kernel.

### A workspace is a volume; the tree goes in and dist/ comes out as tar (SR2)

A build gets its own docker volume at `/work`. A holder container, created and never started,
keeps the volume in use (so the label sweep cannot prune it while the build lives) and is what
`docker cp` copies the tree into and `dist/` out of. Nothing on the host is shared with the
sandbox. The tree is owned by the sandbox's `node` user, so the build can rewrite any file it is
given. Each step also runs under `timeout -s KILL` inside its container, so it ends even if
nothing outside is left to stop it.

### sandbox-runner holds the runtime, and decides everything about the container (SR3)

`src/Services/Dcms.SandboxRunner` is the only container with the Docker socket. Its API
(`Dcms.Shared.Contracts.Sandbox`) is the whole contract:

| Call | Does |
| --- | --- |
| `POST /workspaces` | a fresh workspace (and a sweep of what dead callers left) |
| `PUT /workspaces/{id}/tree` | the source tree, as tar |
| `POST /workspaces/{id}/run` | one step: `Install` or `Build`, an `npm`/`pnpm`/`yarn` command, a timeout of at most 15 min |
| `GET /workspaces/{id}/dist` | `dist/` as tar, 404 when there is none |
| `DELETE /workspaces/{id}` | removes it |

The caller names a step and a command; the command runs after the image name, so it can name no
Docker option. The image, runtime, read-only root, dropped capabilities, no-new-privileges,
limits, environment and network (install: bridge, build: none) come from the runner's own
configuration (`SandboxOptions`). A tree is re-written on the way in — directories and plain
files only, inside `/work`, owned by the sandbox user, plain modes — so links, devices and
escaping paths never reach the volume. Output is kept as a bounded tail while it is read.

The runner holds no credentials and sits on an internal network, `sandbox-api`, with
site-builder and the two telemetry receivers: membership is its access control, as for
script-runner. It runs as root inside its container only because the socket is `root:docker`,
with every capability dropped, no-new-privileges and a read-only root. site-builder lost
`DOCKER_HOST`, its docker CLI and all Docker code; it speaks HTTP to the runner.

### Backends behind one interface (SR5 seam)

`IWorkspaceBackend` (create, put tree, run, get dist, delete) is what the API calls.
`DockerBackend` is the one implementation. The rules every backend applies — workspace ids, the
tree re-write, the output tail, the command allow-list and the timeout ceiling — live outside it
(`Workspaces`, `SandboxOptions.Invalid`), so a second backend inherits them.

### The Kubernetes backend, when there is a cluster (SR5)

Not built yet (user, 2026-12-02: no cluster; nothing untested ships). The mapping it will follow:

| Docker today | Kubernetes |
| --- | --- |
| volume `dcms-build-<id>` | a PVC labelled `dcms.build=1`, in a dedicated `dcms-sandboxes` namespace |
| holder container | not needed: a PVC exists on its own. The sweep deletes labelled PVCs and Pods older than an hour |
| `docker cp -a -` into the holder | a short-lived io Pod mounting the PVC, `tar -x` from attached stdin (`pods/attach`) |
| `docker cp …/dist -` | the same io Pod, `tar -c dist` over `pods/exec` |
| `docker run` per step | a Pod per step: `runtimeClassName: gvisor`, `runAsUser: 1000`, `runAsNonRoot`, `readOnlyRootFilesystem`, `allowPrivilegeEscalation: false`, `capabilities.drop: [ALL]`, `seccompProfile: RuntimeDefault`, limits from `SandboxOptions`, an `emptyDir` `/tmp` with a `sizeLimit`, `activeDeadlineSeconds` = the step's timeout |
| `--network none` / `bridge` | NetworkPolicy by the Pod's `dcms.step` label: `build` denies all egress; `install` reaches the npm registry (or a registry proxy) only |
| output and exit code | the Pod's log (`tailLines`/`limitBytes`) and its container's terminated state |
| image by local tag | the sandbox image by digest from the registry |

The namespace enforces Pod Security Admission `restricted`, which refuses `hostPath`, privileged
Pods and added capabilities at admission, whatever the runner asks for. A ResourceQuota and a
LimitRange cap it. The runner's ServiceAccount may only create, get, list and delete Pods and
PVCs, read Pod logs and use `pods/exec` and `pods/attach`, in that namespace and nowhere else.
Callers and the API do not change. One open point: a `ReadWriteOnce` PVC binds the step Pods of
a workspace to one node; with a local-path provisioner they follow the volume.

## Consequences

- A compromised site-builder can run npm, pnpm or yarn in a sandbox, and nothing else. A
  compromised runner is still root on the host (it holds the socket); its attack surface is five
  routes with validated input, on a network only site-builder and telemetry share.
- The log-janitor's read-only socket proxy stays; it can start nothing.
- Every new sandboxed workload (multi-language Functions, SR4) is a profile on this runner,
  never another service with the socket.
- Prod needs the same `sudo infra/host/install-gvisor.sh` before builds there run on gVisor.
