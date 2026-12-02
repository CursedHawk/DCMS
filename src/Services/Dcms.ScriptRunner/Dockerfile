FROM registry-gitlab.highgeek.eu/cursedhawk/baas-dcms/mirror/dotnet-sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/ src/
RUN dotnet publish src/Services/Dcms.ScriptRunner/Dcms.ScriptRunner.csproj -c Release -o /app
# C# functions (ADR 0030): .NET's WebAssembly runtime, the curated BCL and dotnet-harness.js, run
# by the same Deno as TypeScript. Only its wwwroot is needed; ScriptRunner__DotnetHarnessPath's
# default points into it.
RUN dotnet publish src/Functions/Dcms.Functions.WasmHost/Dcms.Functions.WasmHost.csproj -c Release -o /tmp/wasmhost \
    && cp -r /tmp/wasmhost/wwwroot /app/dotnet
# ...and dcms-csc, which compiles them at build time, with refs/: what tenant C# compiles against.
RUN dotnet publish src/Services/Dcms.ScriptRunner.CSharp/Dcms.ScriptRunner.CSharp.csproj -c Release -o /app/csc

# esbuild bundles each function at deploy time (ADR 0029); it never runs tenant code. The
# platform binary from npm, pinned by version and checksum and kept in step with the repo's
# esbuild override (pnpm-workspace.yaml). Deno's own `deno bundle` fetches esbuild from npm at
# run time, which this host has no network for.
FROM registry-gitlab.highgeek.eu/cursedhawk/baas-dcms/mirror/dotnet-sdk:10.0 AS esbuild
ARG ESBUILD_VERSION=0.28.2
ARG ESBUILD_SHA256=9573bb2233aab0f9ea7647d5cca9726113cc1768de61d66b17267f4db84488f6
RUN curl -fsSL -o /tmp/esbuild.tgz "https://registry.npmjs.org/@esbuild/linux-x64/-/linux-x64-${ESBUILD_VERSION}.tgz" \
    && echo "${ESBUILD_SHA256}  /tmp/esbuild.tgz" | sha256sum -c - \
    && tar -xzf /tmp/esbuild.tgz -C /tmp && install -m 0755 /tmp/package/bin/esbuild /esbuild

# The TypeScript compiler reads each function's input and output types into JSON Schema at deploy
# time (type-schemas.js); it reads tenant code and never runs it. Pinned by version and checksum,
# kept in step with the repo's own (node_modules) and TypeScriptPackage in the integration tests.
# Only the compiler and its lib .d.ts files are kept.
FROM registry-gitlab.highgeek.eu/cursedhawk/baas-dcms/mirror/dotnet-sdk:10.0 AS typescript
ARG TYPESCRIPT_VERSION=5.9.3
ARG TYPESCRIPT_SHA256=10e108c9cf7d5f2879053dff18515fb405abf2ccef63eaaf017d9c571687a1d3
RUN curl -fsSL -o /tmp/typescript.tgz "https://registry.npmjs.org/typescript/-/typescript-${TYPESCRIPT_VERSION}.tgz" \
    && echo "${TYPESCRIPT_SHA256}  /tmp/typescript.tgz" | sha256sum -c - \
    && tar -xzf /tmp/typescript.tgz -C /tmp \
    && mkdir -p /typescript/lib && cp /tmp/package/lib/typescript.js /tmp/package/lib/lib.*.d.ts /typescript/lib/

# Pyroscope .NET profiler, as in the other services (TODO/PYROSCOPE-INTGERATION-PLAN.MD). Only
# the .NET host loads it; a script's Deno process starts with a cleared environment.
FROM registry-gitlab.highgeek.eu/cursedhawk/baas-dcms/mirror/dotnet-sdk:10.0 AS pyroscope
ARG PYROSCOPE_DOTNET_VERSION=1.5.1
ARG PYROSCOPE_DOTNET_SHA256=4c666fd08a4cb3f0806e2147d0167ab512866affa519106f868a00c616af6848
RUN apt-get update && apt-get install -y --no-install-recommends binutils && apt-get clean \
    && curl -fsSL -o /tmp/pyroscope.tar.gz \
       "https://github.com/grafana/pyroscope-dotnet/releases/download/pyroscope-${PYROSCOPE_DOTNET_VERSION}/pyroscope.${PYROSCOPE_DOTNET_VERSION}-musl-x86_64.tar.gz" \
    && echo "${PYROSCOPE_DOTNET_SHA256}  /tmp/pyroscope.tar.gz" | sha256sum -c - \
    && mkdir /pyroscope && tar -xzf /tmp/pyroscope.tar.gz -C /pyroscope \
    && strip --strip-unneeded /pyroscope/Pyroscope.Profiler.Native.so

FROM registry-gitlab.highgeek.eu/cursedhawk/baas-dcms/mirror/dotnet-aspnet:10.0-alpine-extra AS runtime
# No Kerberos on these images. Npgsql prefers GSS encryption by default, and probing for it
# made .NET print a libgssapi_krb5 load error at the first connection; nothing here uses it.
ENV PGGSSENCMODE=disable
# Alpine, not Ubuntu: its security database lists only CVEs that have a fix, and apk upgrade
# takes every one published when the image is built, so the scanners see what is left to do.
# Deno runs the flow scripts (ADR 0025); its permission checks are the sandbox, so a minor
# upgrade happens on purpose, in a commit, with the escape probes in ScriptRunnerTests passing.
# Deno from Alpine edge: a musl build (the official binary is glibc-only), and the 2.9 line --
# 3.24's own deno is 2.7.4, behind a dozen advisories. Same gcc and musl as 3.24; its few leaf
# libraries (sqlite, icu, simdutf) come from edge with it. `~2.9`: a move to 2.10 fails the
# build here instead of changing the runtime silently. util-linux-misc: choom and prlimit,
# which every confined process starts under (Confined.cs).
RUN apk upgrade --no-cache && apk add --no-cache curl util-linux-misc \
    && apk add --no-cache --repository=https://dl-cdn.alpinelinux.org/alpine/edge/main \
       --repository=https://dl-cdn.alpinelinux.org/alpine/edge/community 'deno~2.9' \
    && deno --version
COPY --from=esbuild /esbuild /usr/local/bin/esbuild
COPY --from=pyroscope /pyroscope/Pyroscope.Profiler.Native.so /pyroscope/Pyroscope.Linux.ApiWrapper.x64.so /opt/pyroscope/
ENV CORECLR_ENABLE_PROFILING=1 \
    CORECLR_PROFILER={BD1A650D-AC5D-4896-B64F-D6FA25D6B26A} \
    CORECLR_PROFILER_PATH=/opt/pyroscope/Pyroscope.Profiler.Native.so \
    LD_PRELOAD=/opt/pyroscope/Pyroscope.Linux.ApiWrapper.x64.so \
    LD_LIBRARY_PATH=/opt/pyroscope \
    PYROSCOPE_PROFILING_ENABLED=1 \
    PYROSCOPE_APPLICATION_NAME=script-runner \
    ScriptRunner__DenoPath=/usr/bin/deno \
    ScriptRunner__EsbuildPath=/usr/local/bin/esbuild
WORKDIR /app
COPY --from=build /app .
COPY --from=typescript /typescript /app/typescript
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Dcms.ScriptRunner.dll"]
