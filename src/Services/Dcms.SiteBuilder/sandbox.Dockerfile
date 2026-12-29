# The ephemeral, per-build sandbox image for Mode B (untrusted React) site builds.
# The SiteBuilder service launches one throwaway container from this image per build
# phase with: a scrubbed env (no platform secrets), --cap-drop ALL,
# --security-opt no-new-privileges, a read-only rootfs, hard cpu/memory/pids limits,
# and — for the build phase — no network. Install runs with --ignore-scripts, so no
# package lifecycle script ever executes here.
# Alpine, not Debian: its security database lists only CVEs that have a fix, and apk upgrade
# takes them at build. npm, pnpm and yarn all pick the musl builds of native toolchain packages
# (rollup, esbuild, swc) from a lockfile, and installs run --ignore-scripts, so nothing compiles.
FROM node:24-alpine
RUN apk upgrade --no-cache

# Pre-activate the package managers so a build never fetches one. corepack ships with Node.
# They are prepared into /opt/corepack, not root's home: builds run as `node` with HOME=/work
# and corepack looks for its cache under HOME, so before this every build downloaded the newest
# pnpm or yarn from npmjs during install (unpinned) and kept it in the work dir. The entrypoint
# now seeds HOME's cache from here; a site that pins another version in package.json's
# packageManager still downloads that one during install, as before. pnpm 12 fetches its native
# binary on first run, so both run once here.
# npm is replaced too: the copy bundled with Node lags on tar fixes, and npm extracts the
# tenant's (untrusted) tarballs. pnpm 12 bundles tar 8, the only line with the 2026-11
# extraction fixes; npm (11 and 12 alike) still bundles tar 7.
ENV COREPACK_DEFAULT_TO_LATEST=0 COREPACK_ENABLE_DOWNLOAD_PROMPT=0
RUN npm install -g npm@11.21.3 \
    && corepack enable \
    && export COREPACK_HOME=/opt/corepack \
    && corepack prepare pnpm@12.25.1 --activate \
    && corepack prepare yarn@1.22.22 --activate \
    && pnpm --version && yarn --version \
    && chmod -R a+rX /opt/corepack

# Seeds HOME's corepack cache, once per build (the build phase finds the install phase's copy
# in the build's /work volume). /work is node's so a fresh volume mounted there is too; the
# tree arrives by `docker cp` owned by node as well (SandboxTar).
RUN printf '%s\n' '#!/bin/sh' \
      'cache="${HOME:-/tmp}/.cache/node/corepack"' \
      '[ -e "$cache" ] || { mkdir -p "${cache%/*}" && cp -R /opt/corepack "$cache"; }' \
      'exec "$@"' > /usr/local/bin/dcms-entry \
    && chmod +x /usr/local/bin/dcms-entry \
    && install -d -o node -g node /work

# The way out of the install step (ADR 0051), run from this image by compose's npm-proxy service.
COPY infra/npm-proxy/proxy.mjs /opt/npm-proxy/proxy.mjs

# Never run the untrusted build as root, even inside the sandbox.
USER node
WORKDIR /work
ENTRYPOINT ["/usr/local/bin/dcms-entry"]
