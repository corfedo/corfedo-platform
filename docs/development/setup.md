# Development setup

This page covers the tools, package restore, the `./dev/run` commands, the browser toolchain and local image builds. Tests are
in [Tests](tests.md) and [Explicit checks](explicit-checks.md).

## Prerequisites

Docker with BuildKit, Python 3, curl and the .NET SDK pinned in `global.json`. A running installation (platform roles,
PostgreSQL, an identity provider and the engine) is set up as described in the
[operator documentation](https://docs.corfedo.ai/operate/single-host/).

```sh
python3 dev/checks/architecture.py
python3 dev/checks/test_sources.py
dotnet restore Corfedo.slnx --locked-mode
dotnet build Corfedo.slnx -m:2 -p:TreatWarningsAsErrors=true
python3 dev/checks/tests.py --no-build
```

## `./dev/run` commands

| Command | What it does |
| --- | --- |
| `test:web` | Locked npm install, production build and unit tests of the browser client. |
| `web-api:generate` | Builds the Host and regenerates the tracked browser schema and client from local OpenAPI input. |
| `web-api:check` | Compares a temporary regeneration with the tracked files without modifying them. |
| `contracts:generate`, `contracts:check`, `contracts:release` | The [contract snapshot](contract-snapshot.md); declaring a release is in [release compatibility](release-compatibility.md). |
| `test:release` | Release verification from a clean clone (below). |
| `node ARGS`, `npm ARGS` | The project-local Node and npm (below). |

## Package restore

`NuGet.Config` restores every package, `Corfedo.Engine.Protocol` and Corfedo Troupe included, from nuget.org without
credentials. `Corfedo.Engine.Protocol` uses the `CorfedoEngineRelease` pin in `Directory.Packages.props` and a content hash in
the lock files. Restore and publish never read adjacent repositories or the engine's proto files.

To restore through other package sources, for example a registry that holds a release before it is published, set
`RestoreConfigFile` to the path of a file named `NuGet.Config`. `dotnet` restores with it instead of the committed
`NuGet.Config`, and the image that the smoke fixture (`PlatformEnvironment`) builds receives it through the `nuget-config` build
context. Lock files apply unchanged: they record package content hashes, not sources.

`test:release` clones the committed platform source and restores it in locked mode into an empty package cache from the declared
feed, so every package, `Corfedo.Engine.Protocol` included, must match the content hash in its lock file. It then runs the Release
build, tests and publish. Its temporary checkout, caches and publish output stay under the ignored `.local/tmp` and are removed on
exit. It writes `.local/logs/release-verification.json` with the platform revision and the engine version and source revision.

## Docker on macOS

Tests start their own containers with Testcontainers. On macOS with Colima, point Docker clients and Testcontainers at the VM
socket:

```sh
export DOCKER_HOST=unix://$HOME/.colima/default/docker.sock   # the VM's socket
export TESTCONTAINERS_DOCKER_SOCKET_OVERRIDE=/var/run/docker.sock
```

## Browser toolchain

`./dev/run node --version` installs or verifies the pinned project-local Node 26.10.0. `./dev/run npm ...` runs its npm 11.19.1
in `src/Corfedo.Channel.Web/client/`, with downloads cached under `.local/npm-cache`. These commands do not replace global tools.
The macOS and Linux ARM64/x64 archives and their SHA-256 values are pinned in `dev/node-release.json` from the
[official Node release](https://nodejs.org/en/blog/release/v26.10.0) and its checksum file. Setup is idempotent and fails on a
checksum or version mismatch.

Node is a development and static-build tool; ASP.NET Core serves the production frontend assets. The Vite build writes them to
`src/Corfedo.Channel.Web/wwwroot`; publish adds brotli and gzip variants, and the Web role serves them with `MapStaticAssets`.
Every other GET outside the server endpoints and the static folders (`assets`, `branding`, `licenses`) receives the client
document, so client routes may contain dots (`/security/packages/npm.lodash`). The issuer's `oauth` and `.well-known` paths
count as server endpoints, so discovery probes there see 404 rather than the document.

The runtime frontend emits bundled dependency notices and includes the generated Hey API runtime notice. The image's frontend
stage pins the `node:26.10.0-bookworm-slim` manifest digest and runs `npm ci` before copying source, with its own download cache.

For hot reload, run a local platform, set `CORFEDO_DEV_CERTIFICATES` to a directory holding `web.crt` and `web.key` (a
certificate for the workspace hosts, such as `*.corfedo.localhost`) and `ca.crt` (the CA of the platform's certificate), set
`CORFEDO_DEV_BACKEND` when the platform does not listen on `https://localhost:58081`, run `./dev/run npm run dev` and open the
workspace host on the Vite port, such as `https://local-corfedo.corfedo.localhost:5173`. Vite binds loopback. Only Web API and
OIDC callback paths are proxied, with the original `Host`, so the platform resolves the workspace from it. The identity
provider's redirects must include that host on port 5173; product CORS and Secure cookies stay unchanged.

The client's own structure and conventions are in [its README](../../src/Corfedo.Channel.Web/client/README.md).

## Building the image

Local image builds target the host architecture (`linux/arm64` on Apple Silicon, `linux/amd64` on x86-64) with the default
write/execute protection. Publish compiles ReadyToRun code for that architecture; the `Corfedo.Host` lock file covers both
`linux-x64` and `linux-arm64`. The `DOTNET_GCHeapHardLimit` build argument bounds SDK memory (the smoke fixture passes 4 GiB);
publish uses one MSBuild process and no compiler server.

Images use exact version and digest pins. Docker restores from project manifests and lock files before copying source, with a
NuGet cache mount for publish. `.dockerignore` admits only build inputs and excludes reference material, tests, docs, secrets and
local state.

The image restores `Corfedo.Engine.Protocol` from nuget.org at the pinned release with locked restore. For a locally changed
protocol, pass a folder holding the packed package as the `engine-protocol` build context together with its version:

```sh
docker build --build-context engine-protocol=PATH --build-arg ENGINE_PROTOCOL_VERSION=VERSION .
```

That build restores the package from the folder into a separate package folder, without the lock files, and compiles the
platform pin as VERSION. The `nuget-config` build context (a folder holding a `NuGet.Config`) replaces the committed restore
configuration, as `RestoreConfigFile` does for `dotnet`.

`CLIENT_MODE=demo` builds the public demo client, with the `POSTHOG_KEY` and `AI_SIGN_IN` build arguments; the standard build
fails when its output contains demo code. What the built image runs is in
[Configuration](../operations/configuration.md#platform-image).
