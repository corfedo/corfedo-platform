# Tests

This page covers the default backend suite: the test projects, the runner, fixtures and the rules tests follow. Explicit
engine, smoke and browser checks are in [Explicit checks](explicit-checks.md); browser client unit tests run with
`./dev/run test:web` ([Setup](setup.md)).

## Running the suite

Tests provision their own containers with Testcontainers for .NET and need only a Docker engine (see [Setup](setup.md#docker-on-macos)
for Colima). Each test process starts one PostgreSQL 18.7 container from a local `corfedo-test-postgres` image that already holds
the migrated template. The first test process after a schema change builds that image; images older than a day are removed when a
newer one is built.

```sh
python3 dev/checks/tests.py [project ...]
python3 dev/checks/tests.py --changed [BASE]
dotnet test tests/Corfedo.Channel.Api.Tests --filter FullyQualifiedName~PublicSearchApiTests
```

`dev/checks/tests.py` builds once and runs the default tests of every test project. Each project runs as one or more jobs, each a
test process with a filter. Features runs as four jobs: its classes dominated by real-time lease waits (`LONG_CLASSES` in the runner)
and its Search and Indexing namespaces (`NAMESPACE_JOBS`) each overlap the rest. A job whose
filter selects no tests fails. The runner sizes itself to the hardware threads it may use (a container's cpuset included) and keeps
about two tests in flight per hardware thread: one job at a time per four threads, each with up to eight concurrent collections, so
16 threads run four jobs at once and a 4-thread CI runner runs one. A 2-thread runner runs one job with four collections. `--slots`
sets the number of jobs at once and `--parallel` the concurrent collections in each. `--no-build` skips the build and runs the
output of the last `dotnet build` of the solution. Logs, TRX files and `summary.json` go to `.local/logs/tests`; the exit code is
non-zero when any job fails. Runs from every checkout on one machine take a shared lock and run one at a time, because two suites
at once overload PostgreSQL and fail tests with unavailable-database errors.

`--shard K/N` runs shard K of N and builds only its test projects. Shards are packed longest first by the job durations in
`JOB_SECONDS`, taken from `summary.json` of a run on four hardware threads; a job without an entry counts as 60 seconds, so a new
project or Features job gets an entry once it has run. CI runs the suite as six shards on parallel runners, and the release check
runs it whole on one machine.

`--changed [BASE]` runs only the test projects that own the code changed since the merge base with `BASE` (default `main`).
Changes to Contracts, Data, Runtime, Client, Generators, Host, the `Corfedo.Testing*` projects or build files select every
project. Channel and Host tests also run the areas behind them, so a full run remains the final check. For a focused run, use the
owner project with a filter, as in the last command above.

## Test projects

The default suite runs the Unit and Integration tests of twelve projects. Every test class has one class-level `Category` trait.
EndToEnd, Smoke and Browser facts are Explicit and run only when selected ([Explicit checks](explicit-checks.md)).

| Project | Owner |
|---|---|
| `Corfedo.Features.Tests` | Access, authorization, repositories, sources, indexing, fleet, integrations, maintenance and Gateway search |
| `Corfedo.Intelligence.Tests` | Dependencies, vulnerabilities, advisories, versioning and weaknesses |
| `Corfedo.Ai.Tests` | Agent runs and execution, scripting, providers, profiles, conversations, traces and spending |
| `Corfedo.Tools.Tests` | The tool catalogue: arguments, records and text output |
| `Corfedo.Channel.Api.Tests` | Public HTTP API and OpenAPI contracts |
| `Corfedo.Channel.Mcp.Tests` | MCP contracts, tools, transport and official SDK interoperability |
| `Corfedo.Channel.Web.Tests` | Web API and HTTPS smoke |
| `Corfedo.Channel.Integrations.Tests` | Inbound processing, Slack and Teams sessions, sends, relays and deliveries |
| `Corfedo.Host.Tests` | Commands, startup, composition, identity composition, transport, architecture and stack RPC smoke |
| `Corfedo.Runtime.Tests` | Runtime, internal clients and low-level integrations |
| `Corfedo.Identity.Tests` | OAuth issuer, protocol, interactions and credential validation |
| `Corfedo.Data.Tests` | Persistence, migrations and database isolation |

Gateway scenarios run on one transport. Features, Identity and Intelligence tests call the Gateway in process, and Channel and
ingress tests reach it over gRPC. Transport parity lives in the Host transport tests and in Features tests of wire properties
(maximum responses, escaping, invocation lifetime, transport equivalence). Default transport and OIDC tests use real HTTPS, signed
JWTs, code/PKCE validation and independent Web providers. The local HTTPS forge provider tests exercise protocol and error
behaviour without real forge credentials; normal development setup neither generates nor provisions a real GitHub App key.

## Support libraries and fixtures

Shared infrastructure is in `Corfedo.Testing`; application fixtures without Host are in `Corfedo.Testing.Application`; Host-backed
fixtures and engine environments are in `Corfedo.Testing.Hosting`. Leaf assemblies supply mediator registration. Fixtures used by
one slice stay there; fixtures used by several slices go to their project's `Fixtures/`. Test projects never reference one another
or link source files. The Slack and Teams fakes are described in their READMEs
([Slack](../../tests/Corfedo.Testing/Slack/README.md), [Teams](../../tests/Corfedo.Testing/Teams/README.md)).

## PostgreSQL in tests

Each PostgreSQL test owns clones of a process-local migrated template in the process's PostgreSQL container, which the
Testcontainers resource reaper removes when the process exits. There is one template per test process; unrelated tests keep
separate mutable databases. Templates contain schemas and migration seed data; tenants, sessions, roles, hosts and mutable state
belong to individual tests. Connections to a template are disabled after migration. Migration tests use
`PostgresDatabase.CreateEmptyAsync()`. Database unavailability fails tests rather than skipping them.

With `dotnet test`, `tests/xunit.runner.json` allows eight concurrent collections per assembly; `dev/checks/tests.py` sets the
number for each job. The admin pool allows eight connections. Test database connection strings set no pool size, because hosts
size their pools from `Database:MaxConnections`; idle connections close after one second. Fixture hosts use the process's pooled
product data source, as a deployment does. Tests that count the physical sessions an operation holds opt in with `observeSessions`
on the forge, serving and search fixtures, which opens the Gateway's product sessions unpooled (`ForgeSessionObservation`).
Admission limits belong to their host (a singleton service), not to static state, so tests of separate hosts run in parallel;
individual race and fencing tests keep explicit concurrency.

## Time and other shared state

Default TLS and RSA material is immutable within a process; fixtures own their handles, and trust-separation tests create fresh
authorities. Profile files in one test process share one default OAuth key set; tests that need distinct keys pass their own.
`TestTimeProvider` or persisted expiry controls business time; bounded waits cover actual asynchronous work.

Corfedo Work takes the times of leases and reconciliation records from the database clock, which `TestTimeProvider` does not move.
Tests read a record's Work fields with `LeaseOperations.ReadAsync` or `ReconcileOperations.ReadAsync`, compare its times with the
record's `ReadAt`, and move them with `Corfedo.Work.Testing.RecordAgeing`: by the remaining lease to expire it, by the delay to make
it due, or negatively to postpone it. A state that needs a claim or a failed run comes from a real one.

## Tests that pass for every user and machine

A test passes, and proves the same thing, as root or another user, in a container or on Linux or macOS, under any umask. A check
that needs a particular environment is an Explicit check ([explicit-checks.md](explicit-checks.md)), which fails when its inputs
are missing; no test skips itself at run time or depends on the user. `dev/checks/test_sources.py` rejects file mode changes and
reads of the process user outside `ContainerWorkspace`, and attribute changes, chmod, chown and skipped tests anywhere.

- Don't use file permissions to cause a failure or to show that nothing was written: root ignores them. Inject the failure at a
  seam instead, such as a delegating `IStorageDriver` passed to `EngineArtifactStorage` or a local server that answers 403. Such a
  wrapper is placed like any other fixture (see Support libraries and fixtures), in the matching `Corfedo.Testing` library once
  several projects use it.
- Driver tests use what every user meets: missing paths, symbolic links, hard links, a file where a directory is expected, and
  modification times set in the past, which any write moves to now.
- Containers run as users other than the test's, so files and directories they read get `ContainerWorkspace.ShareReadOnly` and
  directories they write get `ContainerWorkspace.ShareWritable`, whatever the host's umask. Asserting the mode product code gives a
  file is fine.
- A container that writes into the test's directories runs as `ContainerWorkspace.TestUser`, as Control and the engine share one
  user in a deployment. On Linux, bind mounts keep the writer as owner, and the test could not move or delete files a container
  user wrote.
- Files a container needs from the operating system come from its image (`ContainerWorkspace.ReadImageFileAsync`), not the host.
