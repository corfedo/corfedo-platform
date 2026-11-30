# Serving

This page explains how Control admits engine nodes, decides which search nodes hold which builds, publishes them and reports why a
repository waits. The code is in the Fleet area (`src/Corfedo.Features/Fleet`); settings are in
[engine configuration](../../operations/configuration-engine.md), and the engine side of the protocol is documented in the
[corfedo-search](https://github.com/corfedo/corfedo-search/tree/main/docs) repository.

## Node admission

A node is admitted when it first registers over Control's engine listener with a workload certificate that names its role and ID
(`spiffe://<trust domain>/engine/<search|indexer>/<node ID>`). There is no enrollment step and no bearer token. Engine nodes of any
release register, serve and claim builds when their wire version and artifact formats are among those the platform supports
(`EngineCompatibility`); registration selects the highest version both sides support. The engine release a node reports is
provenance only, so an engine pin bump needs no migration. A search node also reports its capacity at registration: managed memory,
disk and `max_assignments` (at most 16,384 shard entries).

`engine-node revoke|drain|resume|status --configuration FILE` run as host commands of the platform image with
`ConnectionStrings:Migration` and a JSON file `{"NodeId": "…"}`. Each prints the node's status: role, incarnation, `State`,
`RegisteredAt`, `RevokedBefore`, whether it is admitted, and `SafeToRemove`. A node that never registered is `NotFound`.

| Command | Effect |
| --- | --- |
| `revoke` | Refuses the node's certificates issued before now and its current registration, and makes it unroutable. The node returns by registering with a certificate issued afterwards, without a restart. |
| `drain` | Search nodes only: `State` becomes `Draining` (below). |
| `resume` | Search nodes only: `State` becomes `Active` again. |
| `status` | Prints the status only. |

`drain` and `resume` refuse an indexer, and repeating one changes nothing.

## Readiness and draining

A search node's copies count as ready while its process has not announced its stop and its heartbeat is within
`Fleet:Policy:HeartbeatTimeout`; a draining node qualifies as an active one does. It may receive reads while it is admitted, has not
announced its stop, and both its raw heartbeat and its readiness report for the current incarnation are within `HeartbeatTimeout`;
time Control did not observe is not excused for reads. It keeps its copies while its heartbeat, with unobserved time excused, is
within `HeartbeatTimeout` plus `MissingGrace`; a stop announcement does not end that.

A draining node keeps serving its copies and receives no new ones, and Control places each of its copies on another node beside the
replica count. The node keeps its copies until it no longer qualifies to keep them; when no other node has room they stay on it, and
`serving-status` gives the repository's `WaitingReason`. `Draining` survives restarts within that time until `resume`. A process
that registers under the ID once the previous one no longer keeps its copies makes the node `Active`; a process that returns earlier
stays `Draining`.

`SafeToRemove` is true when every build with a copy on the node has the serving policy's replica count of ready copies on other
admitted, routable nodes that are not draining, and for a node without copies; it is null for an indexer. The commands judge a ready
copy with the `Fleet:Policy` timings of the process that runs them.

## Placement

A search process holds every build its desired set lists, including several builds of one repository. A refresh places the target
build on the processes that already hold the repository when they have room for every build they keep, so a replica count of one
refreshes on one process; other processes are added only for missing capacity. R complete copies of one build require distinct
nodes. Processes on one host need separate persistent runtime directories and listeners.

Placement admits a copy against the node's registered capacity with the engine's load charges, so a placement that fits loads once
the node's other loads finish:

- Memory: the retained bytes plus the largest envelope stay within the node's managed memory. A shard retains its declared resident
  bytes and loads within the engine's shard load charge more.
- Module index: a search node builds a module index per tenant from the partition 0 shards it loads. Each tenant placed on a node
  keeps its index's base slack (`EngineLimits.ModuleIndexBaseBytes`). The node's largest transient charge covers one tenant's
  rebuild: `ModuleIndexBuildBytes` plus `ModuleIndexBaseBytes`, the largest partition 0 size and one and a half times the largest
  partition 0 resident bytes among the tenant's shards on the node, each its own maximum. A partition 0 declares twice its module
  share resident, and a rebuild decodes at most `ModuleIndexDecodedPerShareByte` (3) bytes per share byte.
- Disk: artifact sizes stay within the node's disk capacity.
- Assignments: a node holds at most its reported `max_assignments` shard entries. Assignment sets travel in parts within the
  engine's message limits.

Engine memory and load admission can still refuse a load; FAILED is explicit and never counts as READY. These are deployment
requirements, not production storage sizing or performance claims.

## Publication and retention

Serving policy is persisted in PostgreSQL, and every Control replica observes changes without restart. `serving-policy configure
--configuration FILE` takes a JSON object with `ReplicaCount` (1–3, default 1), `RetentionSeconds` (30–3600, default 300) and
optionally `ExpectedRevision` (at least 1); property names are case-sensitive and other properties are ignored. A file without
`ExpectedRevision` declares the policy: it replaces the current policy at any revision, so a deployment job can apply the same file
repeatedly. A file with `ExpectedRevision` changes the policy only at that revision and is refused otherwise. In both cases a policy
equal to the current one changes nothing, a different one is written as the next revision, and the command prints the resulting
revision. It uses `ConnectionStrings:Migration`. Decreasing retention does not shorten an existing retirement promise.

At most one previous version is retained. Even spare capacity cannot cut over again until the retention deadline, so retention also
limits publication cadence. Retained copies are not repaired; failed copies can make historical pins unavailable.

## Serving status

`serving-status --configuration FILE` with JSON `TenantId` and `RepositoryId` reads one coherent administrative snapshot. Stdout is
JSON; diagnostics go to stderr. It starts no runtime role and requires the privileged deployment credential.

The output shows the policy, publication pins, persisted replica counts, a typed waiting reason, the retry time and the last Control
evaluation time. Reasons include `refresh_requires_two_processes` (the only eligible process lacks room for the serving and target
builds together), `insufficient_serving_replicas`, `retention`, `bytes`, `shards` and `nodes`. Build age, target publication wait and
the last publication's request-to-cutover time use PostgreSQL timestamps; missing builds or publication times are null. Stored READY
counts are dated controller evidence, not a live search-availability probe or a freshness SLA. `FailedEvents` counts the
installation's failed events ([failed events](../../operations/configuration.md#failed-events)).
