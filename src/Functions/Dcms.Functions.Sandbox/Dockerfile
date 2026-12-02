# A tenant environment's function sandbox (ADR 0041): the agent, the C# worker (.NET itself,
# ReadyToRun) and Deno with the session harness. sandbox-runner starts one per tenant
# environment with no network, a read-only root and runsc where the host has it; script-runner
# reaches its agent over a unix socket. No profiler, no telemetry agent: nothing here sends
# anything anywhere, and nothing here may.
FROM registry-gitlab.highgeek.eu/cursedhawk/baas-dcms/mirror/dotnet-sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/ src/
RUN dotnet publish src/Functions/Dcms.Functions.Sandbox/Dcms.Functions.Sandbox.csproj -c Release -r linux-musl-x64 --self-contained false -p:PublishReadyToRun=true -o /app/agent \
    && dotnet publish src/Functions/Dcms.Functions.Worker/Dcms.Functions.Worker.csproj -c Release -r linux-musl-x64 --self-contained false -p:PublishReadyToRun=true -o /app/worker \
    && cp src/Services/Dcms.ScriptRunner/session-harness.js /app/

FROM registry-gitlab.highgeek.eu/cursedhawk/baas-dcms/mirror/dotnet-aspnet:10.0-alpine-extra AS runtime
# Deno from Alpine edge, the 2.9 line, as script-runner's (its Dockerfile says why). A move to
# 2.10 fails the build here rather than changing the runtime silently. util-linux-misc: choom
# and prlimit, which every function process starts under (Confined.cs).
RUN apk upgrade --no-cache && apk add --no-cache util-linux-misc \
    && apk add --no-cache --repository=https://dl-cdn.alpinelinux.org/alpine/edge/main \
       --repository=https://dl-cdn.alpinelinux.org/alpine/edge/community 'deno~2.9' \
    && deno --version
# No diagnostics IPC (its socket would be one more way in), and a read-only root is fine.
ENV DOTNET_EnableDiagnostics=0 \
    DOTNET_gcServer=0
COPY --from=build /app /opt/dcms
USER $APP_UID
ENTRYPOINT ["dotnet", "/opt/dcms/agent/Dcms.Functions.Sandbox.dll"]
