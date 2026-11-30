using Corfedo.Data.Entities.System;

namespace Corfedo.Runtime.Snapshots;

/// <summary>
/// A dependency of a held value: a change kind with the tenant and key the kind defines. Rows of an observed tag reach the
/// value's next refresh without starting one, for sources that account for every revision of a sequence.
/// </summary>
public readonly record struct SnapshotTag
{
    public SnapshotTag(ChangeKind kind, Guid? tenantId, string? key) => (Kind, TenantId, Key) = (kind, tenantId, key);

    public ChangeKind Kind { get; }
    public Guid? TenantId { get; }
    public string? Key { get; }
    public bool Observed { get; private init; }

    public static SnapshotTag Observe(ChangeKind kind, Guid? tenantId, string? key) => new(kind, tenantId, key) { Observed = true };

    /// <summary>Changes every value, such as a change to upstream connection configuration; the store drops every entry.</summary>
    public static SnapshotTag All { get; } = new(0, null, null);
}

/// <summary>A refreshed value (null when it no longer exists), or a refresh that waits for more rows.</summary>
public sealed record SnapshotRefresh<TValue> where TValue : class
{
    public SnapshotRefresh(TValue? value, bool pending) => (Value, Pending) = (value, pending);

    public TValue? Value { get; }
    public bool Pending { get; }

    public static SnapshotRefresh<TValue> Wait { get; } = new(null, true);
}
