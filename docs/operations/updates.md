# Updating Corfedo

This page covers updating a deployment whose platform and engine processes you start and stop yourself. Every update runs the new
release's `migrate` with the deployment login (`ConnectionStrings:Migration`) and the same `Database:Grants` roles as before
([configuration](configuration.md#postgresql)).

## Choose the kind of update

| Update | Command | Processes of the running release |
| --- | --- | --- |
| Stopped | `migrate` | Stopped first, started again as the new release |
| Rolling | `migrate --rolling` | Keep running and are replaced one by one |

A release runs beside a list of earlier releases, fixed when it is built, and a rolling update starts only from one of them. An
update from any other release is a stopped update. A refusal changes nothing, so you can try `migrate --rolling` first and fall
back to a stopped update. Builds of one release carry the same version, such as development builds. Between two of them that
differ in migrations, every update is a stopped update, and it can only go to a build that has every migration the database holds.

Finish one update before you start the next: replace every process of the old release first. `migrate` does not check which
processes run. A running process of a release that the database does not allow to start keeps running until it stops, and then
it [cannot start again](#read-why-a-process-does-not-start).

## Run a stopped update

1. Stop every Corfedo process.
2. Back up the database. Unless the new release runs beside the running one, going back means restoring this backup.
3. Run `migrate` of the new release.
4. Start the new release's processes.

## Run a rolling update

1. Run `migrate --rolling` of the new release.
2. Replace the platform processes, in any order.
3. Replace the search nodes one at a time.
4. Replace the indexers.

When the new release targets a newer engine output revision, it rebuilds every repository in the background. Its builds wait for
indexers of the new engine release, so indexing pauses until step 4. Search keeps answering from the builds it already serves.

## Read the result of `migrate`

| Exit code | Output | Meaning |
| --- | --- | --- |
| 0 | One line on standard output | The database is migrated. Or, with `--rolling` only, nothing changed, because a newer release migrated it and still allows this release to start |
| 3 | One line on standard error | Refused. Nothing in the database changed. The line says what the database records and what to do |
| Any other | An error | `migrate` failed. Fix what the error names, if anything, and run the same command again |

For example, `migrate --rolling` of release 1.4.0 on an existing database that records no release prints:

```text
corfedo: The database records no release that migrated it; release 1.4.0 cannot migrate it while Corfedo processes run. This update is a stopped update: stop every Corfedo process, then run migrate without --rolling.
```

| The line says the database | What to do |
| --- | --- |
| Records no release that migrated it, and that this update is a stopped update | Run a stopped update. |
| Was migrated by a release this one does not run beside | Run a stopped update, or update through the releases in between one at a time. When that release is newer than this one, use that release instead. |
| Was migrated by a release whose `migrate` did not complete | Run that release's `migrate` again, in the mode it ran in, until it completes. Then run this one. Or run a stopped update. |
| Was migrated by another build of this release | Run a stopped update. |
| Was migrated by this release, and that `migrate` did not complete | Stop every Corfedo process, then run this release's `migrate` without `--rolling`. No release can start until it completes. |
| Holds migrations this release does not have | The database belongs to a newer release or to a migration history this release does not continue. Use the release that migrated it. A database with another history must be recreated ([configuration](configuration.md#postgresql)). When the line says this release is allowed to start, start its processes without running `migrate`. |

## Read why a process does not start

When the database does not allow a platform process or operator command to start, the process exits before it does any work. Its
standard error (in a container, the container log) shows `Unhandled exception. System.InvalidOperationException:` followed by the
reason. Act on the reason, then start the process again.

| The line says | What to do |
| --- | --- |
| `carries no migrations` | This build cannot run on any database. Use a published build of the release. |
| `records no release that migrated it` | Run this release's `migrate`. |
| `allows no release to start` | A stopped update's `migrate` did not complete. Keep every process stopped and run `migrate` of the release the line names, without `--rolling`, until it completes, or [give up the update](#when-migrate-waits-or-fails). |
| `allows release … to start` or `allows releases … to start`, without this release in the list | Start a release the line lists, or run this release's `migrate` ([choose the kind of update](#choose-the-kind-of-update)). When the line names this release as the one that migrated the database, its `migrate` did not complete: run it again, in the mode it ran in, until it completes. |
| `whose migrations are not those of this build` | When the line ends `run migrate of this build without --rolling`, stop every Corfedo process, then run this build's `migrate` without `--rolling`. When it ends `Run the build that migrated the database`, the database holds migrations this build does not have: run that build. |
| `its migrations do not begin with those of release` | Use the release that migrated the database. To run this release on it, recreate the database ([configuration](configuration.md#postgresql)). |

## When `migrate` waits or fails

`migrate` waits up to two minutes for another running `migrate` to finish. Apart from that wait, each statement waits at most five
seconds for a lock that a running process holds, so the running processes' own queries do not queue behind it, and ends after 30
seconds unless `ConnectionStrings:Migration` sets `Command Timeout`. Past either limit `migrate` fails. A whole run stops after
three minutes. In each case, run the same command again. When a statement times out every time, raise `Command Timeout` in
`ConnectionStrings:Migration`.

While `migrate` applies schema migrations, a platform process or operator command that starts waits for them. This includes a
process of the running release that restarts during `migrate --rolling`. After 30 seconds it fails with a timeout; start it again
once `migrate` has exited.

After a failed `migrate`, the new release's processes cannot start until it completes. After a failed `migrate --rolling`, the
running release can still start and restart.

To give up a stopped update whose `migrate` failed, keep every process stopped and run the previous release's `migrate` without
`--rolling`. When it completes, start the previous release's processes. When it refuses, the failed run applied some of the new
release's schema migrations: finish the update or restore the backup.

If the first `migrate --rolling` on an empty database fails after it applied some schema migrations but before it created
`system.schema_release`, running it again is refused with "The database records no release that migrated it". No process can run
on that database yet, so run `migrate` without `--rolling` once. A first run that failed later completes when you run it again.

## Go back to the previous release

During or after a rolling update, stop the new release's processes and start the previous release's again. They need no
`migrate`: the previous release's `migrate --rolling` changes nothing and exits 0. Do not run its `migrate` without `--rolling`. It
refuses a database that holds the newer release's migrations, and on one that holds none it takes the database over, after which
the newer release cannot start until its own `migrate` runs again. The schema stays the newer release's.

When the newer release targets a newer engine output revision, replace the indexers with the previous release's as well: an indexer
claims only builds at its own output revision, and the previous release requests builds at the older one. Search nodes of either
release serve the builds they hold.

To update again, start the newer release's processes as they are: the database still allows them to start. Running its
`migrate --rolling` first does no harm.

After a stopped update, the previous release can start again only when the new release runs beside it, and then going back works as
above. Otherwise going back means restoring the backup.

## Keep indexing consistent

- After going back from a release that targets a newer output revision, or after lowering `Indexing:Builds:OutputRevision`,
  builds already requested at the higher revision wait for an indexer of that revision. Those repositories are not built again
  at the lower revision until a new commit, a rename, or a change of their index settings or of the workspace's credential masking,
  and a build you request by hand for the same commit is the waiting one.
- Give every Control process of a release the same `Indexing:Builds:OutputRevision`, and do not lower it during a rolling update.
  A Control process accepts builds at a higher output revision than its own and replaces builds at a lower one, so builds go to the
  highest revision any Control process targets and wait for an indexer of that revision. A lowered revision in a release that also
  builds with newer rules makes the Control processes of the two releases replace each other's builds over and over.

The setting is described in [engine](configuration-engine.md#builds).
