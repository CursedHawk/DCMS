# CI only: publishes every .NET service in one SDK container, so the solution compiles once per
# pipeline instead of once per image. The build-dotnet-images job exports the result to
# .ci-publish/<Project>/app and hands each service Dockerfile its own folder as the `build`
# stage (`--build-context build=...`), which replaces the compile there. Local and compose builds
# do not use this file: the service Dockerfiles still build on their own.
#
# Keep each service's steps in step with the `build` stage of its own Dockerfile.
FROM registry-gitlab.highgeek.eu/cursedhawk/baas-dcms/mirror/dotnet-sdk:10.0 AS publish
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/ src/
# admin-api embeds these.
COPY packages/api-client/src/ packages/api-client/src/
COPY packages/site-template-react/ packages/site-template-react/
COPY packages/site-template-angular/ packages/site-template-angular/
COPY packages/site-runtime/src/ packages/site-runtime/src/
# jobs-worker packs each built-in plugin's admin bundle into its release (ADR 0047; the
# plugin-admin-bundles job builds them).
COPY .ci-plugin-admin/ /plugin-admin/
# One parallel build of everything, then publishes that only copy (--no-build): separate
# `dotnet publish` calls each re-ran restore and the reference checks, ~45 s apiece. The
# functions-sandbox image's agent and worker (ADR 0041) are ReadyToRun for its musl runtime, so
# they keep their own full publish.
RUN set -e; \
    svcs="Identity AdminApi JobsWorker ContentApi MediaWorker EmailWorker ScriptRunner \
          SiteBuilder SiteHost AiGateway Edge PlatformApi SandboxRunner"; \
    dotnet new sln -n services -o /tmp/sln; \
    sln=$(ls /tmp/sln/services.sln*); \
    for p in $svcs; do dotnet sln "$sln" add "src/Services/Dcms.$p/Dcms.$p.csproj"; done; \
    dotnet sln "$sln" add src/Services/Dcms.ScriptRunner.CSharp/Dcms.ScriptRunner.CSharp.csproj; \
    dotnet build "$sln" -c Release; \
    for p in $svcs; do \
      dotnet publish "src/Services/Dcms.$p/Dcms.$p.csproj" -c Release --no-build -o "/out/$p/app"; \
    done; \
    dotnet publish src/Services/Dcms.ScriptRunner.CSharp/Dcms.ScriptRunner.CSharp.csproj -c Release --no-build -o /out/ScriptRunner/app/csc; \
    dotnet publish src/Functions/Dcms.Functions.Sandbox/Dcms.Functions.Sandbox.csproj -c Release -r linux-musl-x64 --self-contained false -p:PublishReadyToRun=true -o /out/FunctionsSandbox/app/agent; \
    dotnet publish src/Functions/Dcms.Functions.Worker/Dcms.Functions.Worker.csproj -c Release -r linux-musl-x64 --self-contained false -p:PublishReadyToRun=true -o /out/FunctionsSandbox/app/worker; \
    cp src/Services/Dcms.ScriptRunner/session-harness.js /out/FunctionsSandbox/app/; \
    mkdir -p /out/JobsWorker/app/plugin-admin && cp -r /plugin-admin/. /out/JobsWorker/app/plugin-admin/

FROM scratch
COPY --from=publish /out /
