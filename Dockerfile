# syntax=docker/dockerfile:1.19
FROM node:26.10.0-bookworm-slim@sha256:662933cf47f013bc8e4beb31a6116448427a82057ba7c42c97e4c5ba766504c2 AS frontend
WORKDIR /client
COPY src/Corfedo.Channel.Web/client/package.json src/Corfedo.Channel.Web/client/package-lock.json src/Corfedo.Channel.Web/client/.npmrc ./
RUN --mount=type=cache,id=corfedo-npm,target=/root/.npm npm ci
COPY src/Corfedo.Channel.Web/client/ ./
# `demo` builds the public demo client (src/demo) with the PostHog project key of its analytics and the label of its AI sign-in method.
# Demo components carry `data-corfedo-demo` and the example workspace's fixtures the domain `acme.example`; the standard client contains
# neither, nor PostHog.
ARG CLIENT_MODE=production
ARG POSTHOG_KEY=""
ARG AI_SIGN_IN=""
RUN CORFEDO_POSTHOG_KEY="$POSTHOG_KEY" CORFEDO_DEMO_AI_SIGN_IN="$AI_SIGN_IN" npm run build -- --mode "$CLIENT_MODE" \
    && if [ "$CLIENT_MODE" != demo ] && grep -rqiE 'data-corfedo-demo|acme\.example|posthog' /wwwroot; then echo "The standard client contains demo code." >&2; exit 1; fi
# Replaced by the `engine-protocol` build context (a folder holding a locally packed Corfedo.Engine.Protocol) for local protocol builds.
FROM scratch AS engine-protocol
# Replaced by the `nuget-config` build context (a folder holding a NuGet.Config) to restore through other package sources, such as
# a registry that holds releases before they are published. Its NuGet.Config replaces the committed one; lock files still apply.
FROM scratch AS nuget-config
FROM mcr.microsoft.com/dotnet/sdk:10.0.404@sha256:fe0fd4e93bd2fbb47c883b7a6369e5c8d3db8bf01cdc5981f6ee35fbdf3ff4fb AS build
WORKDIR /source
ARG DOTNET_GCHeapHardLimit=""
# Empty: Corfedo.Engine.Protocol comes from nuget.org at the pinned release with locked restore. A version: the package
# comes from the engine-protocol build context at that version, restored without the (published) lock files. Local packages carry the
# published version numbers, so they restore into a separate package folder that never holds a published copy.
ARG ENGINE_PROTOCOL_VERSION=""
# The publish targets the build container's architecture with ReadyToRun code. Restore covers both image runtimes
# (RuntimeIdentifiers in Corfedo.Host.csproj) and the ReadyToRun compiler.
ARG TARGETARCH
COPY global.json Directory.Build.props Directory.Build.targets Directory.Packages.props NuGet.Config LICENSE NOTICE ./
COPY src/Corfedo.Features/*.csproj src/Corfedo.Features/packages.lock.json src/Corfedo.Features/
COPY src/Corfedo.Ai/*.csproj src/Corfedo.Ai/packages.lock.json src/Corfedo.Ai/
COPY src/Corfedo.Intelligence/*.csproj src/Corfedo.Intelligence/packages.lock.json src/Corfedo.Intelligence/
COPY src/Corfedo.Data/*.csproj src/Corfedo.Data/packages.lock.json src/Corfedo.Data/
COPY src/Corfedo.Contracts/*.csproj src/Corfedo.Contracts/packages.lock.json src/Corfedo.Contracts/
COPY src/Corfedo.Runtime/*.csproj src/Corfedo.Runtime/packages.lock.json src/Corfedo.Runtime/
COPY src/Corfedo.Client/*.csproj src/Corfedo.Client/packages.lock.json src/Corfedo.Client/
COPY src/Corfedo.Generators/*.csproj src/Corfedo.Generators/packages.lock.json src/Corfedo.Generators/
COPY src/Corfedo.Analyzers/*.csproj src/Corfedo.Analyzers/packages.lock.json src/Corfedo.Analyzers/
COPY src/Corfedo.Channel.Web/*.csproj src/Corfedo.Channel.Web/packages.lock.json src/Corfedo.Channel.Web/
COPY src/Corfedo.Channel.Api/*.csproj src/Corfedo.Channel.Api/packages.lock.json src/Corfedo.Channel.Api/
COPY src/Corfedo.Channel.Mcp/*.csproj src/Corfedo.Channel.Mcp/packages.lock.json src/Corfedo.Channel.Mcp/
COPY src/Corfedo.Tools/*.csproj src/Corfedo.Tools/packages.lock.json src/Corfedo.Tools/
COPY src/Corfedo.Channel.Integrations/*.csproj src/Corfedo.Channel.Integrations/packages.lock.json src/Corfedo.Channel.Integrations/
COPY src/Corfedo.Identity/*.csproj src/Corfedo.Identity/packages.lock.json src/Corfedo.Identity/
COPY src/Corfedo.Host/*.csproj src/Corfedo.Host/packages.lock.json src/Corfedo.Host/
# Packages restore into this layer, so a restore layer taken from a build cache brings its packages; only NuGet's download
# cache, which restore alone reads, is a cache mount.
RUN --mount=type=cache,id=corfedo-nuget-http,target=/root/.local/share/NuGet/http-cache \
    --mount=type=bind,from=engine-protocol,target=/engine-protocol \
    --mount=type=bind,from=nuget-config,target=/nuget-config \
    if [ -f /nuget-config/NuGet.Config ]; then cp /nuget-config/NuGet.Config NuGet.Config; fi \
    && if [ -z "$ENGINE_PROTOCOL_VERSION" ]; then \
      DOTNET_GCHeapHardLimit=$DOTNET_GCHeapHardLimit dotnet restore src/Corfedo.Host --locked-mode -p:PublishReadyToRun=true; \
    else \
      export NUGET_PACKAGES=/root/.nuget/packages/local-protocol && rm -rf "$NUGET_PACKAGES/corfedo.engine.protocol" \
      && sed -i -e 's|<clear />|&<add key="engine-protocol" value="/engine-protocol" />|' \
        -e 's|<packageSourceMapping>|&<packageSource key="engine-protocol"><package pattern="Corfedo.Engine.Protocol" /></packageSource>|' NuGet.Config \
      && find src -name packages.lock.json -delete \
      && DOTNET_GCHeapHardLimit=$DOTNET_GCHeapHardLimit dotnet restore src/Corfedo.Host -p:PublishReadyToRun=true -p:CorfedoEngineRelease=$ENGINE_PROTOCOL_VERSION; \
    fi
COPY --chmod=755 <<'EOF' /usr/local/bin/publish-host
#!/bin/sh
set -e
if [ -n "$ENGINE_PROTOCOL_VERSION" ]; then export NUGET_PACKAGES=/root/.nuget/packages/local-protocol; fi
case "$TARGETARCH" in amd64) rid=linux-x64 ;; arm64) rid=linux-arm64 ;; *) echo "Unsupported architecture: $TARGETARCH" >&2; exit 1 ;; esac
DOTNET_GCHeapHardLimit=$DOTNET_GCHeapHardLimit dotnet publish src/Corfedo.Host -c Release -m:1 /p:UseSharedCompilation=false --no-restore -r "$rid" -p:SelfContained=false -p:PublishReadyToRun=true -o /app /p:UseAppHost=false ${ENGINE_PROTOCOL_VERSION:+-p:CorfedoEngineRelease=$ENGINE_PROTOCOL_VERSION}
EOF
# The host is published twice so that client changes do not invalidate compilation: the first publish, without the client,
# compiles and ReadyToRun-compiles the server code; the second is incremental and adds the client build as static web assets.
COPY --exclude=Corfedo.Channel.Web/client src/ src/
RUN publish-host
COPY --from=frontend /wwwroot src/Corfedo.Channel.Web/wwwroot
RUN publish-host
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15@sha256:bfd912c83295ce66d4b706ebb8541b9f14259b0e76fbb88b2751f58ce2399d2e AS runtime
LABEL org.opencontainers.image.licenses="FSL-1.1-ALv2"
# tini runs as PID 1: the kernel ignores SIGABRT sent by PID 1 to itself, so .NET as PID 1 cannot end after an unhandled exception.
# The platform and the engine run as the same UID/GID 10001, so either can delete artifacts the other writes on a shared volume.
RUN apt-get update && apt-get install -y --no-install-recommends tini && rm -rf /var/lib/apt/lists/* \
    && groupadd --system --gid 10001 corfedo \
    && useradd --system --uid 10001 --gid corfedo --create-home --home-dir /home/corfedo --shell /usr/sbin/nologin corfedo
WORKDIR /app
COPY --from=build /app .
USER 10001:10001
ENV CORFEDO_Kestrel__Endpoints__public__Url=http://+:8080
EXPOSE 8080
HEALTHCHECK --interval=10s --timeout=3s --start-period=10s CMD ["bash", "/app/healthcheck.sh"]
ENTRYPOINT ["tini", "--", "dotnet", "Corfedo.Host.dll"]
CMD ["serve", "--profile", "combined"]
