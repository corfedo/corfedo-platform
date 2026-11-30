# Contract snapshot

`contracts/snapshot.txt` records what a release running beside this one reads and writes, so a rolling update can be checked
against the previous release. The public HTTP contract is described separately in [openapi/README.md](../../openapi/README.md).

## Contents

| Section | Records |
| --- | --- |
| `[operations]` | The wire schema of exposed operations |
| `[initializers]` | Property initializers of their MessagePack keys |
| `[failures]` | Failure codes and their numbers |
| `[messages]` | Durable message types by their `[Message]` name |
| `[documents]` | JSON documents the database stores, by table and column |
| `[jobs]` | Corfedo Work job definitions with their key, revision, argument type and subject kind |

## Commands

```sh
./dev/run contracts:generate   # writes the snapshot from the built host (Corfedo.Host describe-contracts)
./dev/run contracts:check      # fails when the snapshot is stale, then compares it with the previous release
./dev/run contracts:release    # copies the snapshot to contracts/previous-release.txt
```

`contracts:check` compares the snapshot with `contracts/previous-release.txt` (`dev/checks/contracts.py`) and prints each change
that breaks the previous release under the rolling-update rules it implements. Until the first public release the comparison
reports without failing. Making a release runs `contracts:release`; there is no previous release yet, so the comparison has nothing
to compare.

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
