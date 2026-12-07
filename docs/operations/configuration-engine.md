# Engine configuration

This page covers the settings that connect the platform to the search engine: Control's engine listener, fleet timing, build
leases, shared artifact storage and the Gateway's read limits. How Control uses them to admit nodes and place builds is in
[Serving](../areas/indexing-and-fleet/serving.md).

## Engine listener

Control serves engine gRPC on a dedicated HTTPS listener, `Kestrel:Endpoints:engine` (an `https://` `Url`; port 8444 in the test
containers). It serves the process's workload certificate (`Workload:*`, see [workload identity](configuration-workload.md))
and requires a client certificate: an X.509-SVID `spiffe://<trust domain>/engine/<search|indexer>/<node ID>` under
`Workload:CertificateAuthorities`, which names the node and role of every call. There is no enrollment and no bearer token.
Gateways dial search nodes with their workload certificate and accept only the routed node's engine ID.

`describe-engine-callers --trust-domain TD --output FILE` writes the `control_ids` (every declared profile that runs Control) and
`gateway_ids` (every profile that runs the Gateway) that an engine configuration lists.

## Fleet timing

| Key | Default | Range | Meaning |
| --- | --- | --- | --- |
| `Fleet:Policy:HeartbeatTimeout` | `00:00:30` | 10 s–5 min | A search node's copies count as ready, and it receives reads, while its heartbeat is within this |
| `Fleet:Policy:MissingGrace` | `00:00:30` | 1 s–5 min | A node keeps its copies while its heartbeat is within `HeartbeatTimeout` plus this |
| `Fleet:Policy:OperationConcurrency` | 2 | 1–16 | Repository reconciliation runs one Control process converges at once |
| `Fleet:Policy:Claim` | `00:00:30` | 5 s–5 min | The lease of a reconciliation run, renewed while it lasts |
| `Fleet:Policy:SafetySweep` | `00:15:00` | 1 s–1 h | After this a converged record runs again |
| `Fleet:Policy:Waiting` | `00:00:05` | 1–30 s | When a record that is not converged runs again without a request |

The `engine-node` commands judge a ready copy with these timings, so they run with the values Control has.

## Builds

Gateway and Control read `Indexing:Builds:Lease` and `MaximumAttempts` and `Indexing:Artifacts:Backend`; the other keys are read by
the roles named.

| Key | Default | Range | Meaning |
| --- | --- | --- | --- |
| `Indexing:Builds:Lease` | `00:01:00` | 30 s–1 h | How long an indexer holds a claimed build on the Corfedo Work lease source `indexing.build`, renewed by its renewals and progress reports |
| `Indexing:Builds:MaximumAttempts` | 3 | 1–10 | Attempts before a build fails |
| `Indexing:Builds:ValidationLease` | `00:00:30` | 5 s–5 min | Control: the completion validation lease, renewed every third |
| `Indexing:Builds:ReclaimGrace`, `OrphanGrace` | `00:05:00`, `01:00:00` | up to 1 day, 7 days | Control: grace periods of the storage sweep, which runs every minute |
| `Indexing:Builds:AffinityWindow` | `00:00:15` | 0–5 min | Control: how long a claimable build waits for an indexer with free slots whose repository cache built it last; idle indexers claim at least every 5 s |
| `Indexing:Builds:CachePurgeRetention` | `30.00:00:00` | 1–365 days | Worker: age after which cache purge feed entries are deleted; an indexer whose position is older wipes its cache |
| `Indexing:Builds:OutputRevision` | The pinned engine's | at least the oldest revision it serves | The output revision builds target; only indexers advertising it claim them. Set when the installation runs another engine release |
| `Indexing:Artifacts:Backend` | `shared` | letters, digits, `_`, `-` | The engine configuration's name of the artifact namespace |
| `Indexing:Artifacts:MaximumBuildBytes` | 16 GiB | | The build cap |

Every Control replica settles expired build leases: the attempt expires, its completion capacity is released, and the build becomes
due again or fails. Control needs the shared secret key directory to issue scoped clone credentials.

## Shared storage

Control and the Worker require the shared storage settings:

| Key | Meaning |
| --- | --- |
| `Storage:Driver` | `Disk` (default) or `S3` |
| `Storage:Disk:Root` | One pre-provisioned persistent local root |
| `Storage:S3:Bucket`, `Storage:S3:Region` | The bucket and its region |
| `Storage:S3:Prefix`, `ServiceUrl`, `ForcePathStyle`, `CredentialsFile` | Optional. Without a credentials file the default AWS credential chain applies, including the web identity token file and role that IAM roles for service accounts provide |

On disk, indexers write the root, search nodes and the Worker read it, and Control reads and deletes from it (mounted writable for
Control). On S3 it is a bucket that never had versioning enabled; the platform checks the marker and the versioning status at
startup and before each sweep. Engine artifacts live under `attempts/`, and accepted artifacts stay at the keys the indexer wrote.
The Worker reads accepted dependency evidence from the same namespace, mounted read-only on disk.

The storage identity in the namespace's `.corfedo-root-id` marker is not a setting. The first `artifact-storage configure` generates
it, stores it in `system.shared_storage` and writes the marker; Control and the Worker read it from the database. They start before
it is active; until then their storage calls fail as not configured, the sweep does nothing and no build is admitted. Control's
storage sweep measures the namespace, charges the storage budget and deletes unreachable attempt output.

`artifact-storage configure --configuration FILE` takes the storage settings and build cap and sets how the storage is bounded
(`Dedicated` volume or `Shared` filesystem on disk, `Unbounded` on S3), the budget, the headroom (disk only) and the outstanding
limits; admission opens after the next sweep. It claims only an empty namespace without a marker inside no other marked namespace,
or the namespace it claimed before. It refuses another installation's marker and a database that holds limits or attempt output but
no claim, and on S3 a store that does not enforce conditional creates and SHA-256 checksums. `artifact-storage status` reports the
limits, the measured bytes and, on disk, free space.

## Gateway reads

`Search:Reads` binds the Gateway's read budget and admission. Effective limits are the smaller of client input and deployment
configuration. One monotonic deadline covers waiting and every execution phase; uncertain RPC consumption keeps its entire reserved
work debit. Saturated admission returns `resource_exhausted`; waiting expiry returns `deadline_exceeded`. The bounds apply per
Gateway process, so replicas multiply them; they imply no installation-wide quota or measured throughput.

| Key | Default | Range |
| --- | --- | --- |
| `Deadline` (for a read that asks for none) | `00:00:05` | 1 ms–60 s |
| `MaximumDeadline` (caps a client's deadline and `timeout:` in search text; the unary invocation lifetime must exceed it) | `00:00:15` | `Deadline`–60 s |
| `MaximumWorkUnits` | 268435456 | 1–4294967296 |
| `ConcurrentGroups` | 16 | 1–16 |
| `MaximumPageSize`, `MaximumSnippetBytes`, `MaximumContentBytes`, `MaximumFileBytes` | 1000, 16 KiB, 1 MiB, 32 MiB | up to the default |
| `ActiveRequests` / `QueuedRequests` | 256 / 2048 | active 1–1024, queued 0–4096 |
| `ActivePerTenant` / `QueuedPerTenant` | 64 / 1024 | same, at most the instance limit |
| `ActivePerActor` / `QueuedPerActor` | 16 / 256 | same, at most the tenant limit |
| `ActivePerNode` / `QueuedPerNode` | 64 / 1024 | same |

When a search covers repositories on several search nodes, its results come in the same order as from one search node. This
takes extra calls to those search nodes before the search. They share the search's deadline and work limit, and
`ConcurrentGroups` limits how many run at once, as it does for the search. Repositories for which no search node answers these
calls are reported unavailable for that search. While any of those search nodes runs an engine release that cannot rank with the
others, as during a rolling update, results can come in a different order than from one search node.

Actor identity is installation-wide; sessions cannot multiply its allowance. `Search:Tally` is the admission lane of `search.tally`,
counted apart from `Search:Reads`, with the same keys and ranges and the defaults 64/256 requests, 16/64 per tenant, 2/4 per actor
and 16/256 per node; its deadline, work and group concurrency come from `Search:Reads`.

| Key | Default | Range | Meaning |
| --- | --- | --- | --- |
| `Search:EngineConnections:MaximumConnections` | 256 | 1–1024 | Incarnation-bound reusable engine channels, counting loading and leased retired generations |
| `Search:EngineConnections:ConnectTimeout` | `00:00:05` | 1–30 s | |
| `Search:Routing:MaximumBytes` | 256 MiB | 1–256 MiB | Routing state, loaded at startup and refreshed in the background |
| `Search:Routing:RebuildTimeout` | `00:00:30` | 1–60 s | |
| `Search:ReadEvents:MaximumRetainedBytes` | 16 MiB | 4 KiB–1 GiB | Read events held per Gateway |

Engine connections use mutual TLS with the workload identity and accept the node's engine ID, not its host name; redirects and
outbound HTTP proxies are disabled. Several HTTP/2 connections handle the server's advertised stream limit, application admission
still bounds RPCs, keepalive pings are disabled and RPC deadlines are mandatory. Channel reuse never replaces live route admission.
Routing pressure evicts complete permission entries or reports `resource_exhausted`, without truncating access or a complete
replica. Warm reads use in-memory authority and fail closed when the PostgreSQL feed is stale; persisted continuation reads and
writes are the database exceptions.

Read events: nonblocking publisher admission reserves estimated event and envelope bytes before copying scope IDs. Full admission
drops the event and increments `corfedo.gateway.read_completed.dropped` with `reason=budget|invalid|publish_failed`;
`corfedo.gateway.read_completed.reserved_bytes` exposes outstanding reservations. One in-memory channel per Gateway batches up to 32
events with a 100 ms flush interval. The handler has a five-second batch deadline, catches failures and increments
`corfedo.gateway.read_completed.failed_batches`, releases bytes, and never retries or persists a read-event envelope; in-flight read
events are lost on process exit. Only eligible browser search submissions contribute private history; query text and result content
are absent from read-event logs.

## Procedures

- Node removal: `engine-node drain` a search node and remove its pod once `engine-node status` reports `SafeToRemove`.
- Artifact storage recovery: when `artifact-storage configure` refuses a database that holds limits or attempt output but no claim,
  insert the claim of its original storage, or start with a new database and empty storage.
