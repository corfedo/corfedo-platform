# Contract snapshot

`contracts/snapshot.txt` records what a release running beside this one reads and writes, so a rolling update can be checked
against the previous release. The public HTTP contract is described separately in [openapi/README.md](../../openapi/README.md).

## Contents

| Section | Records |
| --- | --- |
| `[operations]` | The wire schema of exposed operations |
| `[initializers]` | Property initializers of their MessagePack keys |
| `[failures]` | Failure codes and their numbers |
| `[change-kinds]` | Change feed kinds and their numbers |
| `[messages]` | Durable message types by their `[Message]` name |
| `[documents]` | JSON documents the database stores, by table and column |
| `[strict-documents]` | JSON columns written through EF value conversions, whose readers reject unknown members, with the members their own serializer writes |
| `[schema]` | The head migration and the tables and columns the EF model maps |
| `[grants]` | The statements of each database grant set |
| `[jobs]` | Corfedo Work job definitions with their key, policy revision, policy digest, argument type and subject kind |

A polymorphic JSON type names the property that carries its discriminator in a `discriminator <property>` line, then lists its
derived types as `union <discriminator> <type>` lines, and each derived type's members follow in its own `type` block. An `enum`
block lists each value as its section's serializer writes it: a number, or a quoted string under a serializer that writes enums
as strings. In `[strict-documents]` a platform type that several documents reach is listed once, after the first of them, and the
snapshot fails to generate when their serializers write it differently. The snapshot also fails to generate when a property stored
through a value conversion, on an entity type or one of its complex types, has a type that is, or contains as nullable underlying
type, array element type or generic argument, a platform type other than an enum, and is not one of the `[strict-documents]` types
whose serializer it knows. `audit.events.Detail` is free-form JSON text and is not recorded.

`[schema]` starts with `migration <id>`, the head migration, then has a `table <schema>.<table>` block per mapped table with one
`column <name> <store type>` line per column. ` required` marks a column that is not nullable, and a last ` default <sql>` gives
the database default: default SQL, a default value as a SQL literal, a computed column's `GENERATED ALWAYS AS (<sql>) STORED`
(or `VIRTUAL`) or an identity column's `GENERATED ALWAYS AS IDENTITY` (or `BY DEFAULT`). `[grants]` has a `set <grant set>`
block per grant set with one line per statement of its template for the role `runtime_role`, without comments.

## Commands

```sh
./dev/run contracts:generate   # writes the snapshot from the built host (Corfedo.Host describe-contracts)
./dev/run contracts:check      # fails when the snapshot is stale or breaks the release this one runs beside
./dev/run contracts:release    # writes contracts/previous-release.txt for the declared release
```

The newest release that `CorfedoRunsBeside` in `Directory.Build.props` declares ([release compatibility](release-compatibility.md))
is the baseline, and `contracts/previous-release.txt` holds its snapshot below a `release <version>` line. Without a declared
release there is no baseline and the file must not exist.

`contracts:check` compares the snapshot with the baseline (`dev/checks/contracts.py`), prints each change that breaks the
baseline release and fails when there is one. It also fails when `contracts/previous-release.txt` does not hold the declared
baseline, or exists while the list is empty. `./dev/run test:release` and the release workflow run the same check on the tagged
commit and check its declaration: the baseline must be the newest release tag whose version is lower than `Version`, wherever that
tag is in the history, and the file must hold that tag's snapshot. They also require every migration of the baseline's tag unchanged
on the tagged commit; only the model snapshot changes.

| Section | A finding |
| --- | --- |
| `[jobs]` | A removed job; a changed policy digest under the same policy revision, which Corfedo Work refuses to run beside; a lower policy revision; a changed argument type; argument members and their types under the JSON rules of `[messages]` and `[documents]` |
| `[strict-documents]` | Any added or removed property, union case, enum value or discriminator, also an optional one, because readers reject unknown members; a changed discriminator; a removed document; a changed member type |
| `[failures]` | A removed or renumbered code; an added code is not a finding, because a caller rebuilds a code it does not know from the gRPC status |
| `[change-kinds]` | A removed or renumbered kind; an added kind is not a finding |

`PreviousReleaseCompatibilityTests` in `Corfedo.Data.Tests` checks the database side of the baseline, whose `[schema]` and
`[grants]` sections `contracts:check` does not compare. It migrates an empty database to this head and reports a table or column the
baseline maps that is gone or has another type; a column it maps as nullable that is `NOT NULL`; a column it maps with a default that
has no default, identity or generated value, because its inserts omit such a column when the value is the CLR default; a column it
maps that is a generated column or a `GENERATED ALWAYS` identity column, which rejects written values, without recording that same
kind; a column it does not map on a table it maps that is `NOT NULL` without a default, identity or generated value; and a privilege
the baseline's grant set gives that this release's set does not, or a baseline grant statement that fails. Privileges are compared
on the schemas, tables, columns and sequences that exist in a database at the baseline's head migration, so a statement on all
tables of a schema does not cover a table only this release has. The baseline's head migration must be one of this release's
migrations.

Without a baseline only this comparison is skipped. The other tests of the class run without one: tests of each rule on variations
of the current snapshot, and a test that applies the comparison to the current snapshot itself, so the migrated database gives no
finding for its `[schema]` section and its `[grants]` statements give no privilege that this release's grant sets do not.

`./dev/run contracts:release` writes the baseline from the declared release's tag. When to declare a release, the rules for
changes while one is declared, and the release steps are in [release compatibility](release-compatibility.md).

## Message and subscription rules

Event types carry a stable name, `[Message("area.name")]`, which subscription keys use instead of the CLR name. The operation
catalogue generator checks these declarations:

| Code | Rejects |
| --- | --- |
| CFD040 | A malformed message name |
| CFD041 | A duplicate message name |
| CFD042 | A contract type declared outside the `Corfedo.*` assemblies |
| CFD043 | A subscription outside its area |
| CFD044 | A subscription key declared twice |
| CFD045 | A subscription topic that is not a `[Message]` event of `Corfedo.Contracts` |
| CFD046 | A subscription declaration that is not a static readonly `JobDefinition<TEvent>` |

The generator also emits the Host's subscription list from every `[Subscription]` definition.
