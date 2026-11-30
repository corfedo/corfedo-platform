using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;

namespace Corfedo.Runtime.Snapshots;

/// <summary>
/// Loads one cached type for <see cref="SnapshotStore{TKey, TValue}"/> and maps change-feed rows to the values they affect.
/// PostgreSQL stays the authority: every value a source returns is read from current rows.
/// </summary>
public interface ISnapshotSource<TKey, TValue> where TKey : notnull where TValue : class
{
    /// <summary>Names the store in metrics, logs and configuration (<c>Snapshots:&lt;Name&gt;</c>).</summary>
    static abstract string Name { get; }
    /// <summary>The change kinds <see cref="Changed"/> and <see cref="MayAffectLoading"/> react to; the store receives no other rows.</summary>
    static abstract IReadOnlySet<ChangeKind> Kinds { get; }
    /// <summary>
    /// Reads the current value. Null means not found; it is returned to waiters and not retained. A read that grows past
    /// <paramref name="maximumBytes"/> fails with <c>resource_exhausted</c> instead of finishing.
    /// </summary>
    Task<TValue?> LoadAsync(TKey key, long maximumBytes, CancellationToken cancellationToken);
    /// <summary>Retained bytes of the objects the value owns.</summary>
    long Size(TValue value);
    /// <summary>Tags the held value depends on; the store indexes them.</summary>
    void Tags(TKey key, TValue value, ICollection<SnapshotTag> tags);
    /// <summary>Tags a feed row changes, or <see cref="SnapshotTag.All"/> for a change to every value, which drops every entry.</summary>
    void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags);
    /// <summary>Whether a row may affect a key whose load is running (its tags are not known yet). Conservative.</summary>
    bool MayAffectLoading(TKey key, ChangeFeedRow row);
    /// <summary>
    /// Refreshes a held value for the rows applied since it was built. Null requests a full load; <see cref="SnapshotRefresh{TValue}.Pending"/>
    /// installs nothing and retries after the next tick. Sources without deltas return null.
    /// </summary>
    Task<SnapshotRefresh<TValue>?> RefreshAsync(TKey key, TValue current, IReadOnlyList<ChangeFeedRow> rows, CancellationToken cancellationToken);
}
