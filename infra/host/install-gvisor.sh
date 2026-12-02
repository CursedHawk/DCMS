#!/usr/bin/env bash
#
# Installs gVisor's runsc and registers it with Docker as the runtimes "runsc" and "runsc-fn", so
# untrusted Mode B site builds and tenant function sandboxes run on gVisor's user-space kernel
# instead of the host's (kanban #680, SR1; ADR 0041).
#
#   sudo infra/host/install-gvisor.sh
#
# The one host step that needs root, and the deploy user has none: run it once per host.
# scripts/deploy.sh checks for the runtime on every deploy, builds on gVisor once it is there,
# and names this script when it is not. Re-running is safe: it upgrades runsc to the newest
# release and leaves the rest of daemon.json as it found it.
#
# No container restarts. A new runtime is one of the settings dockerd reloads on SIGHUP.
# (live-restore is deliberately left alone: it cannot be combined with Swarm mode, which is
# active on vps1.)
set -euo pipefail

[ "$(id -u)" -eq 0 ] || { echo "install-gvisor: run as root: sudo $0" >&2; exit 1; }
command -v apt-get >/dev/null || { echo "install-gvisor: Debian/Ubuntu hosts only" >&2; exit 1; }

arch="$(dpkg --print-architecture)"
install -d -m 0755 /etc/apt/keyrings
curl -fsSL https://gvisor.dev/archive.key | gpg --dearmor --yes -o /etc/apt/keyrings/gvisor.gpg
echo "deb [arch=$arch signed-by=/etc/apt/keyrings/gvisor.gpg] https://storage.googleapis.com/gvisor/releases release main" \
  >/etc/apt/sources.list.d/gvisor.list
apt-get update -qq
apt-get install -y -qq runsc
runsc --version | head -1

# Merge, never overwrite: the host's log limits and anything else in daemon.json stay.
daemon_json=/etc/docker/daemon.json
[ -f "$daemon_json" ] && cp -p "$daemon_json" "$daemon_json.bak.$(date +%Y%m%d%H%M%S)"
python3 - "$daemon_json" <<'EOF'
import json, os, sys
path = sys.argv[1]
config = json.load(open(path)) if os.path.exists(path) and os.path.getsize(path) else {}
runtimes = config.setdefault("runtimes", {})
runtimes["runsc"] = {"path": "/usr/bin/runsc"}
# Function sandboxes (ADR 0041): their agent binds a unix socket on a volume script-runner reads.
# gVisor keeps sockets in its own kernel unless told to make them on the host, so they get a
# runtime of their own; site builds keep plain runsc.
runtimes["runsc-fn"] = {"path": "/usr/bin/runsc", "runtimeArgs": ["--host-uds=create"]}
tmp = path + ".tmp"
with open(tmp, "w") as f:
    json.dump(config, f, indent=2)
    f.write("\n")
os.replace(tmp, path)
EOF

systemctl reload docker
for _ in 1 2 3 4 5; do
  docker info --format '{{json .Runtimes}}' | grep -q '"runsc-fn"' && break
  sleep 1
done
docker info --format '{{json .Runtimes}}' | grep -q '"runsc-fn"' \
  || { echo "install-gvisor: dockerd did not pick up the runsc runtimes -- see journalctl -u docker" >&2; exit 1; }

# Proof it runs: gVisor answers uname with its own kernel version, not the host's. The build
# sandbox image is already on a deployed host, so nothing is pulled from Docker Hub.
image="$(docker images --format '{{.Repository}}:{{.Tag}}' | grep -m1 'site-build-sandbox:latest' || true)"
if [ -n "$image" ]; then
  inside="$(docker run --rm --runtime=runsc --network none --entrypoint uname "$image" -r)"
  echo "install-gvisor: kernel inside a runsc container: $inside (host: $(uname -r))"
  [ "$inside" != "$(uname -r)" ] || { echo "install-gvisor: the container saw the host kernel" >&2; exit 1; }
else
  echo "install-gvisor: no site-build-sandbox image here yet; skipped the test run"
fi
echo "install-gvisor: done. The next deploy builds sites and runs function sandboxes on gVisor."
