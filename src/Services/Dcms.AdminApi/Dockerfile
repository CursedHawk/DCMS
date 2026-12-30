FROM registry-gitlab.highgeek.eu/cursedhawk/baas-dcms/mirror/dotnet-sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props global.json ./
COPY src/ src/
# Dcms.AdminApi embeds the @dcms/api-client runtime source, the
# site-template-react scaffold and the @dcms/site-runtime source as resources
# (see ApiClientGen), so all three must be in the build context even though
# nothing here compiles TypeScript.
COPY packages/api-client/src/ packages/api-client/src/
COPY packages/site-template-react/ packages/site-template-react/
COPY packages/site-template-angular/ packages/site-template-angular/
COPY packages/site-runtime/src/ packages/site-runtime/src/
RUN dotnet publish src/Services/Dcms.AdminApi/Dcms.AdminApi.csproj -c Release -o /app

# Pyroscope .NET profiler (TODO/PYROSCOPE-INTGERATION-PLAN.MD). The release ships the native
# library with debug info -- 181 MB; stripped it is 13 MB, and only the stripped copy reaches
# the runtime image. musl x86_64, matching the aspnet base (Alpine).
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
# curl backs the compose healthcheck; git drives real two-parent merge commits
# on the conflict-resolve path (the Forgejo REST API only makes single-parent commits).
# Alpine, not Ubuntu: its security database lists only CVEs that have a fix, and apk upgrade
# takes every one published when the image is built, so the scanners see what is left to do.
RUN apk upgrade --no-cache && apk add --no-cache curl git
# Loaded into the CLR at startup; pushes to PYROSCOPE_SERVER_ADDRESS (x-otel-env in compose).
# Kill switch without a rebuild: CORECLR_ENABLE_PROFILING=0 in the service's environment.
COPY --from=pyroscope /pyroscope/Pyroscope.Profiler.Native.so /pyroscope/Pyroscope.Linux.ApiWrapper.x64.so /opt/pyroscope/
ENV CORECLR_ENABLE_PROFILING=1 \
    CORECLR_PROFILER={BD1A650D-AC5D-4896-B64F-D6FA25D6B26A} \
    CORECLR_PROFILER_PATH=/opt/pyroscope/Pyroscope.Profiler.Native.so \
    LD_PRELOAD=/opt/pyroscope/Pyroscope.Linux.ApiWrapper.x64.so \
    LD_LIBRARY_PATH=/opt/pyroscope \
    PYROSCOPE_PROFILING_ENABLED=1 \
    PYROSCOPE_APPLICATION_NAME=admin-api
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Dcms.AdminApi.dll"]
