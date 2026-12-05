# Architecture

The platform is one .NET executable, `Corfedo.Host`, composed from [Corfedo Troupe](https://github.com/corfedo/corfedo-troupe)
roles. A deployment picks a profile: `combined` runs every role in one process, and each role also has a profile of its own
(`web`, `gateway`, ...). This page maps the roles, projects and areas and names the checks that hold them in place. The checks are
the enforcement. This page only explains them. Other pages are listed in the [documentation index](README.md).

## Roles

| Role | Serves |
| --- | --- |
| `web` | The Web channel for the browser client, workspace setup, browser sign-in and admission, Slack and Teams install callbacks |
| `issuer` | OAuth issuance and sign-in completion |
| `api` | The public HTTP API channel and its bearer token validation |
| `mcp` | The MCP channel and its bearer token validation |
| `gateway` | Most product operations: search, access, identity, Slack, Teams, intelligence, sources and indexing |
| `control` | Indexing and fleet: build coordination, engine nodes, reconciliation, fleet health and the engine listener |
| `worker` | Scheduled Corfedo Work jobs of Intelligence, Maintenance, Sources and Indexing |
| `ai-api` | AI operations: conversations, profiles, providers, run reads |
| `ai-executor` | Agent runs |
| `ai-scripts` | Agent scripts, invoked by the executor |
| `webhooks` | Slack request URLs and Teams messaging endpoints |
| `integrations` | Inbound integration processing, Slack Socket Mode and the Slack and Teams relays |
| `scim` | The SCIM endpoint of workspace directories |

Every operation declares an identifier and the role that owns it, for example
`[Operation("search.files.read", PlatformRole.Gateway)]`. The channels and the AI roles invoke operations through `IGateway`, which
runs the handler in process when the owner is composed there and otherwise calls the owner over the internal gRPC listener with
MessagePack payloads. Only owners marked `[ExposedOwner]` (Gateway, AiApi, AiScripts) serve that listener. Runtime's
`OperationInvoker` admits, authorizes and executes every operation, including system operations and internal steps. Host commands
run system operations of the `Operator` owner, which only the command process hosts.

How a process calls an owner in another process, and what each calling role may assert, is in
[Workload identity](operations/configuration-workload.md). The profiles that combine roles are listed in
[Identity](operations/configuration-identity.md#issuer-and-resource-roles).

## Projects

| Project | Holds | References |
| --- | --- | --- |
| `Corfedo.Contracts` | Exposed and cross-area operation contracts, event contracts, `IGateway`, cross-project ports | none |
| `Corfedo.Data` | EF Core entities, configurations, migrations, database access scopes | none |
| `Corfedo.Tools` | The tool catalogue shared by MCP, the API and the AI executor | Contracts |
| `Corfedo.Client` | The operation transport: gRPC methods, wire format, remote gateway | Contracts |
| `Corfedo.Runtime` | Runtime infrastructure | Contracts, Data |
| `Corfedo.Identity` | The Identity area | Contracts, Data, Runtime |
| `Corfedo.Features` | The product areas, one folder each | Contracts, Data, Runtime, Identity |
| `Corfedo.Intelligence` | The Intelligence area | Features |
| `Corfedo.Ai` | The Ai area | Contracts, Data, Runtime, Tools |
| `Corfedo.Channel.Web` | Browser web API and client | Contracts |
| `Corfedo.Channel.Api`, `Corfedo.Channel.Mcp` | Public API, MCP server | Contracts, Tools |
| `Corfedo.Channel.Integrations` | The Integration delivery area | Features |
| `Corfedo.Host` | Process composition | the projects it composes |
| `Corfedo.Generators` | Source generator of the operation catalogue | none, used as an analyzer by Host |
| `Corfedo.Analyzers` | Roslyn analyzers | none, used as an analyzer by every `src` project |

**Runtime** holds infrastructure only, in its concern folders: `Persistence`, `Execution`, `Authorization`, `Hosting`, `Changes`,
`Snapshots`, `Scheduling`, `Security`, `Audit`, `Paging` and `Configuration`. It declares no operation handler, maps no endpoint and
binds only an allow-listed set of options. Connection pools are created only by `Runtime/Persistence/DatabasePools`.

**Host** holds process composition only: roles, profiles, listeners, calls, commands and generated code. It declares no operation
handler, no gRPC service, no endpoint mapping besides `OperationEndpoint` and the listeners, and no hosted service besides
`CertificateExpiry`.

## Areas

An area owns its handlers, options, background services, event subscriptions and endpoints, all in one project and folder.

| Area | Place | Responsibility |
| --- | --- | --- |
| Identity | `Corfedo.Identity` | OAuth issuer and token validation, API keys, service accounts, client connections, sessions, sign-in, setup sessions, channel admission |
| Access | `Corfedo.Features/Access` | Members, groups, repository access, workspace setup, sign-in connections, SCIM, audit reads |
| Search | `Corfedo.Features/Search` | Code search and reads, discovery, read authority and routing state, the engine read clients |
| Repositories | `Corfedo.Features/Repositories` | Repository catalogue, index configuration, saved contexts, resolution |
| Sources | `Corfedo.Features/Sources` | Forge connections, discovery rules, synchronization, forge adapters, repository forge presence |
| Indexing | `Corfedo.Features/Indexing` | Build requests and claims, artifacts and their storage, rebuilds, recovery, the build coordinator endpoint |
| Fleet | `Corfedo.Features/Fleet` | Engine nodes and their authentication, placements, reconciliation, health, the engine endpoints |
| Integrations | `Corfedo.Features/Integrations` | Slack and Teams apps, installations, account links, conversation bindings, the inbox |
| Maintenance | `Corfedo.Features/Maintenance` | Retention and expiry jobs |
| Settings | `Corfedo.Features/Settings` | The tenant settings snapshot and its writer |
| Integration delivery | `Corfedo.Channel.Integrations` | Inbound processing, Socket Mode, relays, deliveries, integration runs |
| Intelligence | `Corfedo.Intelligence` | Dependencies, vulnerabilities, versioning, advisories, weaknesses |
| Ai | `Corfedo.Ai` | Agent runs and execution, scripting, providers, profiles, conversations, traces, spending |

`Corfedo.Features/Engine` is a helper shared by the Features areas (engine identifiers, node identities, protocol compatibility),
not an area.

How the Fleet area admits engine nodes, places builds and publishes them is in [Serving](areas/indexing-and-fleet/serving.md);
what the platform audits is in the [audit catalogue](reference/audit-catalogue.md).

## How areas talk

An area uses another area through its contract:

- **Operations** through `IGateway`. An entry point such as a background service, event handler or endpoint lives in the area
  whose operations it invokes.
- **Events.** A publisher calls `PlatformEvents.PublishAsync` in its transaction, which requests one Corfedo Work job per
  subscription. A subscription is a static `JobDefinition<TEvent>` field marked `[Subscription("<area>")]` in the subscribing area.
  An area does not subscribe to its own events.
- **Ports** defined by the consumer. When the implementer cannot reference the consumer, the port lives in `Corfedo.Contracts`
  (`IWorkspaceAdmission`, `IApplicationAccess`, ...). Otherwise it lives with the consumer (`IRunBoundAuthority` in Runtime,
  implemented by Ai).

An operation's request, result or stream item, and its shared payload types, are declared in `Corfedo.Contracts` when another area
or a public channel consumes the operation, or when it is marked `[Expose]` for internal role transport, including exposed calls
between roles of the same area. In-process operations used only by their owning area stay beside their handlers, with their local
payload types. Host commands may invoke `Operator` system operations in the command process; those operations stay with their
owning area.

Inside the Features layer (the `Corfedo.Features` folders and `Corfedo.Intelligence`), areas run in the same processes and share row
locks and read models by direct type use, along these edges only:

| From | To | For example |
| --- | --- | --- |
| Repositories | Search | `ReadAuthority`, `ReadAdmission`, `RoutingStore` |
| Search | Repositories | `RepositoryNameMatch` |
| Search | Fleet | `FleetPolicy`, `AcceptedArtifacts` |
| Search, Access, Repositories | Settings | `TenantSettings`, `TenantSettingsSource`, `TenantSettingsWriter` |
| Access | Search | `SearchDiagnosticsAccess` |
| Access, Indexing, Sources, Fleet | Repositories | `RepositoryLock`, `BuildInputs`, `IndexConfigurationValues` |
| Repositories | Sources | `SourceValues` |
| Indexing | Sources | `ForgeCredentialReader`, `ForgeHealth`, `ForgeThrottles` |
| Sources, Fleet | Indexing | `BuildClaims`, `BuildDecision` |
| Indexing | Fleet | `EngineCallAuthentication`, `EngineCaller`, `EngineNodeFences` |
| Intelligence | Fleet, Search, Repositories, Indexing | `AcceptedArtifacts`, `RepositoryLock`, `BuildClaims`, `EngineArtifactReader` |

## Channels

`Corfedo.Channel.Web`, `Corfedo.Channel.Api` and `Corfedo.Channel.Mcp` are the public channels. They reference only Contracts
(Api and Mcp also Tools), invoke every area's operations through `IGateway` on behalf of their callers, and never touch the
database. Endpoints that read the admitted caller carry a channel admission label. `Corfedo.Channel.Integrations` is an internal
workload, the Integration delivery area, and references Features.

## Tenant isolation and execution context

A unit of work gets its database scope only from a Runtime entry point (`InvocationContext`): a Tenant scope for an admitted actor,
a System scope for system and setup operations, an Identity scope for trusted identity work. A small listed set of read-only
loaders and credential stores is the exception. Migration contexts are built only by the `migrate` command's entry point,
`SchemaMigration` in Runtime Persistence, the one file outside `Corfedo.Data` that names the Migration access kind. Every
tenant-owned entity carries the `TenantIsolation` query filter on the bound tenant. Code reads across tenants only through `CorfedoDbContext.AcrossTenants`, `CompileAcrossTenants` or `InScope`, and a compiled
query uses its context only to read `DbSet` properties. Handlers use the current actor and application access, never the raw
invocation authority or channel, and only credential management handlers read credential state.

## Enforcement

- `dev/checks/architecture.py`: project references (`ALLOWED`), Features edges (`FEATURE_EDGES`), Runtime folders and options,
  Host contents, engine client and protocol ownership, credential-state isolation, own-event subscriptions, database scope callers,
  connection pools, repository link writers, the Operator owner and the AI job rules.
- `tests/Corfedo.Host.Tests/Architecture/`: `AreaMap` (the areas as data), `OperationOwnershipTests`, `AreaPlacementTests`,
  `OperationContractPlacementTests`, `ChannelAdmissionTests`, `HostedServicePhaseTests`, `RegistrationExtensionTests`.
- `tests/Corfedo.Channel.Mcp.Tests/Contracts/McpArchitectureTests.cs`: MCP's references and exposed operations.
- `src/Corfedo.Analyzers`: CFD016 (tenant filter bypass) and CFD017 (compiled query context use), tested in
  `tests/Corfedo.Data.Tests/Context/TenantIsolationAnalyzerTests.cs`. `TenantIsolationTests.cs` beside it checks the filters.
- `src/Corfedo.Generators`: operation catalogue diagnostics, among them handler count, exposure, operator and system operation
  rules (CFD001–CFD015) and subscription placement and shape (CFD040–CFD046).
