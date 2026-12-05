# Configuration

This page covers how the platform reads configuration, PostgreSQL connections and grants, process-wide limits, failed events and
what the platform image runs. Other settings have their own pages: [public hosting](configuration-hosting.md),
[identity](configuration-identity.md), [workload identity](configuration-workload.md),
[integrations](configuration-integrations.md) and [engine](configuration-engine.md).

## Environment naming

The host and its commands read configuration only from `CORFEDO_`-prefixed environment variables, with `__` separating levels: the
key `ConnectionStrings:Corfedo` is `CORFEDO_ConnectionStrings__Corfedo`. `DOTNET_` and `ASPNETCORE_` variables keep their ASP.NET
meaning; other variables do not reach the platform configuration. Pages in this folder use the `:` form of a key.

`describe-configuration --output FILE` writes, without any configuration, the sections each serving profile declares and the
sections the operator commands read, as JSON:

| Field | Content |
| --- | --- |
| `environmentPrefix` | `CORFEDO_` |
| `sections` | Each `section` with `options` when it binds a settings type, `owners`, `requirement` (`required`, `optional`, or `unless <Component>` when it is needed only while that component is not composed in the process) and `profiles`, one entry per requirement, Kestrel endpoints included |
| `commands` | Each `section` with the `commands` that read it |

## PostgreSQL

| Key | Meaning |
| --- | --- |
| `ConnectionStrings:Corfedo` | The runtime login: product operations, Corfedo Work and the change feed. |
| `ConnectionStrings:Authentication` | The authentication login ([identity](configuration-identity.md#database-logins)). |
| `ConnectionStrings:Migration` | The deployment login of `migrate` and the operator commands. |
| `Database:MaxConnections` | Connections one process may open, split between its pools, listeners included (default 80). |
| `Database:PasswordFiles:Corfedo`, `:Authentication`, `:Migration` | A file holding the password of the connection string of the same name. |
| `Database:Grants:Runtime` (required), `:Authentication`, `:OAuthIssuer`, `:OAuthValidation`, `:Webhooks` | Comma-separated login roles that `migrate` grants each template to. |

Every replica follows the PostgreSQL change feed (`system.change_feed`, woken by Corfedo Work signals plus polling) on its own
connection. Product connections prepare repeated statements (`Max Auto Prepare=64` unless the connection string sets it; `0` turns it
off). Connect directly or through a session-mode pooler; transaction-mode poolers such as RDS Proxy or PgBouncer in transaction mode
are not supported. Startup logs the split of `Database:MaxConnections` and refuses a budget that leaves fewer than 8 product
connections. A connection string may not set `Maximum Pool Size`. The sum of every process's budget, plus other clients such as
Keycloak and operator commands (80 each) and `superuser_reserved_connections`, must stay within PostgreSQL `max_connections`.

A connection string holds its password, or holds none and a password file supplies it. The file is read when a new physical
connection authenticates with a password, never when a pooled connection is reused, so a replaced file reaches new connections
without a restart. One trailing line break is not part of the password. A connection string that sets `Password` or `Passfile`
beside a password file fails at startup. A missing, unreadable or empty file fails that authentication with an error naming the file
and its setting, which the change feed listener also logs when it cannot reconnect. When the server asks for no password (`trust`
or certificate authentication), the file is not read and does not fail the connection.

Production connection policy is the operator's. Container connections use password authentication. The minimal image has no
Kerberos library, so operators set `GSS Encryption Mode=Disable` in container connection strings; otherwise Npgsql tries optional
GSS encryption and attempts to load that library ([Npgsql parameters](https://www.npgsql.org/doc/connection-string-parameters.html)).

`migrate` creates the installation row and the installation's system actor, so a new database is ready for `/setup` without
further steps. The schema history starts with one baseline migration (`Baseline`), and migrations convert no data. A database whose
migration history (`system.__EFMigrationsHistory`) holds migrations this release does not contain, such as one created before the
baseline, cannot be migrated and must be recreated. `migrate` records the releases allowed to start on the database
(`system.schema_release`). A process starts only when its release is allowed to start and the applied migrations are its own or
begin with its own. `migrate` runs with every Corfedo process stopped, and `migrate --rolling` while the running release's
processes keep running: [updates](updates.md) covers both, their exit codes and their refusals.

After the schema migrations, `migrate` applies the grant templates shipped in the image (`src/Corfedo.Runtime/Persistence/Grants`)
in one transaction. Each named role ends up with its templates' privileges on the platform schemas and no others that the
deployment login granted: new tables get their grants with the release, and a privilege removed from a template is revoked.
Privileges granted by a login other than the deployment login or the tables' owner stay. The `webhooks` login holds hosting, the
change feed, app verification state and inbound record inserts, and no secret envelope that acts in a provider. A combined host
whose issuer and API roles share both connections names both roles for the issuer set and the runtime role for the validation set.

## Process limits

Every Gateway operation other than search reads (access, catalogue, identity, dependency reads, search history, builds) passes one
per-process admission: `2 × ProcessorCount` active, capped at the process's product connections (its share of
`Database:MaxConnections`), and `8 × active` queued oldest first. These are fixed rules, not settings. A full queue returns
`resource_exhausted` (HTTP 429 with `Retry-After: 1`). Search read limits are in [engine](configuration-engine.md#gateway-reads).

Keyed authority caches are snapshot stores configured under `Snapshots:<Name>`, among them `TenantAuthorization`,
`ClientConnection`, `TenantSettings`, `BrowserSession` and `BrowserTicket`. Concurrent misses share one load; a change refreshes
held values in the background and later requests wait for it. Bounds are per process, not RSS guarantees.

| Key | Default | Range | Meaning |
| --- | --- | --- | --- |
| `MaximumBytes` | 256 MiB | 1 KiB–16 GiB | Managed bytes the store holds |
| `LoadSlots` | 8 | 1–64 | Loads at once, each holding a connection |
| `MaximumPendingLoads` | 1,024 | 1–1,000,000 | Distinct keys waiting for a first load; beyond it `resource_exhausted` |
| `WaitTimeout` | 2 s | up to 1 min | Then `unavailable` |
| `LoadTimeout` | 30 s | up to 5 min | |

## Failed events

Events between areas are Corfedo Work jobs, one per subscription. A subscription retries a transient failure on its backoff; any
other failure, and the last attempt's, ends its job as failed, and Corfedo Work keeps it until an operator reruns or discards it.
`failed-events list|rerun|discard --configuration FILE` takes JSON with an optional `Subscription` (the key, for example
`events.fleet.catalog.repository_deletion_requested`), `Limit` (default 50), `After` (the `Next` cursor of the previous page) and
`Jobs` (job IDs). Without a subscription, `list` prints the failed count of every subscription; with one it lists its failed events
newest first, without their content. `rerun` gives each listed job fresh attempts and `discard` deletes it; both require a
subscription and job IDs and print each job's outcome. The command uses `ConnectionStrings:Migration`; stdout is JSON. The Worker
reads the failed count every 30 seconds and reports it as `failedEvents` in `/health/ready`; the count does not make a process
unready.

## Platform image

The image runs `serve --profile combined` by default, as UID and GID 10001 (shared with the engine image so either can delete the
other's artifacts on a shared volume), with `Kestrel:Endpoints:public` at `http://+:8080` and a health check script. Its entrypoint
runs `dotnet` under `tini`, installed from the base image's repository, as PID 1. .NET as PID 1 cannot end itself with SIGABRT after
an unhandled exception, because the kernel ignores that signal for PID 1: on `linux/arm64` the process spins at full CPU, on
`linux/amd64` it exits with 139 (SIGSEGV). Under `tini` it exits with 134 (SIGABRT) on both, so containers need no `init` option.
The final image is non-root and contains only publish output. Building it is covered in
[Setup](../development/setup.md#building-the-image).
