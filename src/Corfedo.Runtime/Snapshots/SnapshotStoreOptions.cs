namespace Corfedo.Runtime.Snapshots;

/// <summary>Limits of one snapshot store, bound from configuration <c>Snapshots:&lt;Name&gt;</c>.</summary>
public sealed record SnapshotStoreOptions
{
    /// <summary>Retained values plus a fixed overhead per entry and per tag.</summary>
    public long MaximumBytes { get; init; } = 256L * 1024 * 1024;
    /// <summary>
    /// Loads and refreshes that read PostgreSQL at once; each holds one connection.
    /// </summary>
    public int LoadSlots { get; init; } = 8;
    /// <summary>
    /// Distinct keys whose first load may wait for a slot; a request beyond it fails with <c>resource_exhausted</c> at once. Keeping it
    /// below the loads the slots finish within <see cref="WaitTimeout"/> refuses excess requests immediately instead of after the deadline.
    /// </summary>
    public int MaximumPendingLoads { get; init; } = 1024;
    /// <summary>How long a request waits for a load; past it the request fails with <c>unavailable</c>.</summary>
    public TimeSpan WaitTimeout { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>Time limit of one load, independent of the requests waiting for it.</summary>
    public TimeSpan LoadTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public void Validate()
    {
        if (MaximumBytes is < 1024 or > 16L * 1024 * 1024 * 1024 || LoadSlots is < 1 or > 64 || MaximumPendingLoads is < 1 or > 1_000_000
            || WaitTimeout <= TimeSpan.Zero || WaitTimeout > TimeSpan.FromMinutes(1) || LoadTimeout <= TimeSpan.Zero || LoadTimeout > TimeSpan.FromMinutes(5))
            throw new InvalidOperationException("Snapshot stores require bounded memory, load slots, pending loads and wait and load time limits.");
    }
}
