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
COPY packages/site-runtime/src/ packages/site-runtime/src/
RUN set -e; \
    for p in Identity AdminApi JobsWorker ContentApi MediaWorker EmailWorker ScriptRunner \
             SiteBuilder SiteHost AiGateway Edge PlatformApi; do \
      dotnet publish "src/Services/Dcms.$p/Dcms.$p.csproj" -c Release -o "/out/$p/app"; \
    done; \
    dotnet publish src/Functions/Dcms.Functions.WasmHost/Dcms.Functions.WasmHost.csproj -c Release -o /tmp/wasmhost; \
    cp -r /tmp/wasmhost/wwwroot /out/ScriptRunner/app/dotnet; \
    dotnet publish src/Services/Dcms.ScriptRunner.CSharp/Dcms.ScriptRunner.CSharp.csproj -c Release -o /out/ScriptRunner/app/csc

FROM scratch
COPY --from=publish /out /
