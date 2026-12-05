# Release compatibility

This page covers the rules for changes while a release is declared to run beside an earlier one, the checks that enforce some of
them, and the release steps that set the declaration. Operators' side of an update is in [updates](../operations/updates.md).

## What running beside a release means

`Version` in `Directory.Build.props` is this release, and `CorfedoRunsBeside` lists the published releases it runs beside. Running
beside a release means that its processes keep working against the database after this release's `migrate --rolling`, and that
this release's processes work beside them. `migrate` records in `system.schema_release` the releases allowed to start and the
release that migrated the database last, or whose interrupted `migrate` is pending; on a database without that record, `migrate`
writes it only when it completes. A process starts only when its release is among the allowed ones and its migrations are the
applied ones, or the first of them when another release migrated the database last. `migrate` and process start compare releases
only for equality and list membership; they never order versions. The checks order them only to find the baseline.

## Declare the releases

- List only published releases that an update to this release may start from, never a newer release.
- Separate releases with semicolons; white space around an entry is trimmed. A release is `major.minor.patch`, since the checks
  parse each part as an integer, and at most 64 bytes. A release that contains a comma or white space is rejected when a process or
  `migrate` reads it.
- The newest listed release is the baseline of the checks ([contract snapshot](contract-snapshot.md#commands)), and it must be
  the newest release tag whose version is lower than `Version`: 0.1.5 released after 0.2.0 has 0.1.4, and 0.2.1 has 0.2.0. No
  check compares the other listed releases.
- An empty list makes every update to this release a stopped update.
- Declare a release only when every rule below held for every change since it.
- To stop declaring a release, empty the list and run `./dev/run contracts:release`, which removes
  `contracts/previous-release.txt`.

## Rules for changes while a release is declared

"The declared release" is each release `CorfedoRunsBeside` lists.

| Change | Rule |
| --- | --- |
| Product schema | Allowed: new tables, new columns that are nullable or have a database default, new indexes on tables small enough to index within `migrate`'s [statement limits](../operations/updates.md#when-migrate-waits-or-fails), since a plain `CREATE INDEX` blocks writes to the table while it builds. `CREATE INDEX CONCURRENTLY` needs a migration that suppresses its transaction and first drops an invalid index of the same name, which a failed build leaves. Not allowed on a table or column the declared release maps: dropping, renaming or retyping it (another `varchar` length is another type), making a column `NOT NULL` or removing its default, turning a column into a generated or `GENERATED ALWAYS` identity column, adding a `NOT NULL` column without a default. Released migrations stay as released. |
| Grants | The declared release's logins keep every privilege that release uses. `migrate` revokes each role's privileges on the platform schemas and applies this release's templates, so a privilege removed from a template is taken from the running declared release. |
| Contracts | The [contract snapshot](contract-snapshot.md) rules for operations, messages, documents, jobs, failure codes and change kinds. |
| Corfedo Work | A Work package update keeps the declared release's Work version working against the Work schema this release's `migrate` applies. |
| `migrate` data steps | `IndexConfigurationValues.RehashAsync` and `InstallationInitialization.EnsureAsync` run while the declared release runs. What they write must stay correct for it. |
| Build policy | When `BuildInputs.Policy` or its hashing changes, raise `BuildInputs.PolicyRevision`. The declared release's Control leaves builds at the higher revision alone. |
| Engine output | With an engine pin whose `EngineCompatibility.OutputRevision` is higher, the declared release's Control leaves builds at the higher revision alone, and they wait for indexers of the new engine. Placement has no upper bound on a build's revision, so the declared release's search nodes are given those builds and must load them; a revision they cannot load raises `EngineCompatibility.MinimumOutputRevision`. A pin that raises it needs an empty list: the declared release's Control rejects search nodes that report the higher minimum. |
| Workspace inputs hash, artifact format | Builds compare these for equality. A change makes the Control processes of the two releases replace each other's builds, so it needs an empty list. |

## What the checks enforce

- `PreviousReleaseCompatibilityTests` in `Corfedo.Data.Tests` migrates a database to this release and reports what the baseline
  maps or is granted that is gone or changed ([contract snapshot](contract-snapshot.md#commands) lists the findings).
- `./dev/run contracts:check` compares the contract sections with the baseline and checks that `contracts/previous-release.txt`
  matches the declaration.
- `BuildDecisionTests.The_build_policy_hash_is_pinned_to_its_revision` fails when the build policy hash changes. Raise
  `BuildInputs.PolicyRevision` and update the revision and hash the test expects.
- `./dev/run test:release` and the release workflow run `contracts:check`'s check on the release's commit, and check that the
  baseline is the newest release tag whose version is lower than `Version`, that `contracts/previous-release.txt` holds that tag's
  snapshot, and that the tag's migrations are unchanged.

Reviewers apply these rules by hand, since no check covers them:

- A new or tightened check, unique, foreign key or exclusion constraint that rows the declared release writes violate.
- A statement that holds a strong lock for long or rewrites a table: a plain `CREATE INDEX` on a table too large to index within
  the statement limits, a column type change, a constraint added and validated in one step. It fails on `migrate`'s timeouts or
  blocks the declared release.
- A changed column default that the declared release relies on. The check compares only whether a default exists.
- A unique index or constraint that the declared release's upserts name as their `ON CONFLICT` target, dropped or changed.
- A changed workspace inputs hash or artifact format, a raised `EngineCompatibility.MinimumOutputRevision`, or a higher
  `EngineCompatibility.OutputRevision` whose builds the declared release's search nodes cannot load.
- A Corfedo Work package update whose schema the declared release's Work version cannot work against.

## Release steps

1. Before tagging, check that `Version` equals the tag without its `v`. With a declared release, `contracts/previous-release.txt`
   must hold its snapshot and its migrations must be unchanged; `./dev/run test:release` checks both.
2. After publishing, when the next cycle opens, raise `Version` and regenerate the lock files with
   `dotnet restore Corfedo.slnx --force-evaluate`.
3. Declare the published release in `CorfedoRunsBeside` and run `./dev/run contracts:release`, or leave the list empty to make the
   next update a stopped update.
