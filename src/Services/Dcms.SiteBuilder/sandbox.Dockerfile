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

# Pre-activate the package managers so the build phase (which has NO network) never
# needs corepack to fetch them. corepack ships with Node. npm is replaced too: the copy
# bundled with Node lags on tar fixes, and npm extracts the tenant's (untrusted) tarballs.
# pnpm 12 bundles tar 8, the only line with the 2026-11 extraction fixes; npm (11 and 12 alike)
# still bundles tar 7, so its findings are suppressed in Dependency-Track until it moves.
RUN npm install -g npm@11.21.3 \
    && corepack enable \
    && corepack prepare pnpm@12.25.1 --activate \
    && corepack prepare yarn@1.22.22 --activate

# umask 0 so files created under the bind-mounted /work by this (possibly
# different-uid) container are readable and removable by the builder service that
# collects dist/ and cleans up the throwaway work dir afterwards.
RUN printf '#!/bin/sh\numask 0000\nexec "$@"\n' > /usr/local/bin/dcms-entry \
    && chmod +x /usr/local/bin/dcms-entry

# Never run the untrusted build as root, even inside the sandbox.
USER node
WORKDIR /work
ENTRYPOINT ["/usr/local/bin/dcms-entry"]
