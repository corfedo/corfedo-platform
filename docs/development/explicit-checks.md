# Explicit checks

EndToEnd, Smoke and Browser tests are Explicit xUnit facts that the default suite skips. This page lists them, their inputs and
how to select them. Select a class through its built xUnit executable after a Debug build; a missing environment input fails the
selection with a diagnostic. Each check owns its clones, containers and runtime volumes and removes what it created on success or
failure.

```sh
dotnet tests/PROJECT/bin/Debug/net10.0/PROJECT.dll -explicit only -class NAMESPACE.CLASS [-class ...]
```

## Engine and storage checks

Engine tests run an engine image of the pinned release (`CorfedoEngineRelease` in `Directory.Packages.props`; the engine tag is `v`
followed by it). Build Debug first, then check the image and the compiled binding against the pin:

```sh
python3 dev/engine_release.py IMAGE
export CORFEDO_TEST_ENGINE_IMAGE=IMAGE
export CORFEDO_TEST_CONTAINER_HOST=host.lima.internal
export CORFEDO_TEST_CONTAINER_WORKSPACE="$PWD/.local/engine-tests"
```

`dev/engine_release.py` reads the engine source revision from the restored `Corfedo.Engine.Protocol` package, which the lock file
holds to its content hash. It requires the image's `org.opencontainers.image.revision` and `org.opencontainers.image.version` labels
to name that revision and the pinned version, and the Features tests' compiled binding to be the package's. `--version VERSION`
checks another release than the pin.

Engine tests use the Docker settings of the backend tests. Engine containers also resolve `host.docker.internal` to the host
gateway, which Docker hosts other than Colima use as `CORFEDO_TEST_CONTAINER_HOST`. The workspace directory must be shared with the
Docker VM. The fixtures give each engine container its configuration as `CORFEDO_*` environment variables (`EngineNodeFiles`) and
bind-mount its workload certificate, key and trust bundle at `/etc/corfedo`. Control runs on the test host with test-only
certificate SANs; no Docker socket mount or privileged container is needed. Engine fixtures keep bounded logs and results under
`CORFEDO_TEST_CONTAINER_WORKSPACE`. Their budgets qualify the pinned corpus; they are not production sizing.

| Project | Class | Covers |
| --- | --- | --- |
| Features | `Indexing.EndToEnd.IndexerIndexingTests`, `IndexerCompletionTests`, `IndexerCapacityTests` | Indexer clone, index and upload, atomic acceptance and graceful stop; queue expiry, storage retry, response loss before and after receipt commit, killed-indexer recovery and competing-indexer capacity across restart |
| Features | `Fleet.EndToEnd.EngineFleetTests` | Two search processes: exact shard READY, publication, retained coexistence, natural retirement, repair and canonical deletion and unload; credential rolls with incarnation fencing, old-token rejection in both directions, single-replica outage and a surviving complete copy |
| Features | `Search.EndToEnd.GatewaySearchTests` | Core Gateway search execution against real engines |
| Features | `Search.EndToEnd.ModuleRankingSearchTests` | Repositories from a test Git server on two search nodes, one replica: a paged search runs the module ranking rounds on every page and returns every file once, in the order of the same search on one node |
| Features | `Search.EndToEnd.ClassicSubstringSearchTests` | Canonical queries through local and remote Gateways against a local engine binary (below) |
| Channel.Api | `EndToEnd.PublicSearchTests` | The public API with its own indexing environment |
| Channel.Mcp | `EndToEnd.McpSearchTests` | The official MCP SDK with its own indexing environment |

Class names are relative to the project's namespace, for example
`Corfedo.Features.Tests.Indexing.EndToEnd.IndexerIndexingTests`. Each search node owns its runtime volume and serves TLS itself.

`ClassicSubstringSearchTests` runs no container: it starts the engine executable named by `CORFEDO_TEST_CLASSIC_ENGINE`, which
builds shards and serves them behind fixture TLS endpoints, and indexes the engine's canonical corpus file named by
`CORFEDO_TEST_CLASSIC_CORPUS` (its case-handling test writes its own corpus). Both variables are required.

The indexing checks use the pinned corpus `octokit/octokit.net` at `7fa5b0fe4a18c9b981b21290c3ca9320b2d6415b`, with 8 MiB
partitions and a 2 GiB indexer admission and container budget. Controlled HTTPS supplies GitHub App metadata; the indexer
performs the actual public Git clone. Live GitHub App credentials and S3 storage are separate qualifications.

`Fleet.Controller.FleetAssignmentScaleTests` (Features) is an Explicit Integration test of readiness at one and two assignment set
changes per second for a node with 13,000 shard entries seeded in SQL; no engine runs.

Features' custom entry point dispatches only test-launched fault children under `Faults/`; every other argument goes to xUnit.
`dev/` holds workspace and release tooling, not backend test harnesses.

## Smoke and browser checks

Smoke and browser checks start their own platform installation in containers (`PlatformEnvironment`): the image built from this
checkout (`corfedo-platform:test`, built with `docker build`; a `RestoreConfigFile` set for `dotnet` reaches it as the
`nuget-config` build context), PostgreSQL with the migrated schema and runtime grants, a test certificate authority with one workload
certificate per role, and the roles they exercise. Nothing depends on a running development stack.

| Project | Class | Covers |
| --- | --- | --- |
| Host | `Smoke.EngineLifecycleTests` | Its own uniquely named indexer registers through two built Control replicas: registration, heartbeat, rejection of an indexer's stop announcement and refusal of a connection without a client certificate |
| Host | `Smoke.GatewayAccessTests` | Two Gateway replicas with real Web mTLS and exact `permission_denied` / `Current product access is required.` assertions |
| Channel.Web | `Smoke.BrowserHttpsTests` | Readiness, document and asset headers, and rejection of an OIDC callback without valid authentication state |
| Channel.Web | `Browser.AccessTests`, `ConnectTests`, `ConversationTests`, `IntegrationsTests`, `ProvisioningTests`, `SetupTests`, `SingleTenantTests`, `SourcesTests` | Real browser flows (below) |

The browser checks use Microsoft.Playwright with Chromium, installed on first run. They add Keycloak with the developer and a
recipient user, two OIDC connections, two web replicas behind an nginx front that names the answering replica, the `scim` role
behind the same front (which forwards HTTPS and is its only trusted proxy), one Gateway and a multi-tenant installation with
fixture workspaces, each on its own host under `corfedo.localhost` (Chromium resolves it to loopback). `SetupTests` and
`SingleTenantTests` start their own installations: one not yet set up, and one single-tenant workspace.

They cover real login, admission at sign-in, membership suspension, cookie-only browser state, antiforgery rejection, logout,
per-host sessions, alias redirects, the workspace selector and finder, the no-access page, sign-in to a workspace whose allowed set
has only another connection, Connect and API keys, the source picker and setup pages, SCIM provisioning (setup, proof, syncing,
Require provisioning, the members' directory states and welcome pages, a directory group, a group offer and detachment, with SCIM
requests sent through the front), workspace setup and recovery, conversations, and the integration settings pages with seeded Slack and Teams apps. They fail on any Content Security Policy
violation in the built client. Screenshots of nonsensitive views go to `.local/logs/`; traces and automatic DOM snapshots stay off
around password forms.
