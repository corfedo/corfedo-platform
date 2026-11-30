using Corfedo.Contracts.Configuration;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Indexing.Artifacts;

public sealed record EngineIndexingOptions : ISettings
{
    public static string Section => "Indexing:Builds";

    public TimeSpan Lease { get; init; } = TimeSpan.FromSeconds(60);
    public int MaximumAttempts { get; init; } = 3;
    // The lease of a completion validation; its holder renews it every third.
    public TimeSpan ValidationLease { get; init; } = TimeSpan.FromSeconds(30);
    // Grace periods reduce churn from late writers; correctness does not depend on them.
    public TimeSpan ReclaimGrace { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan OrphanGrace { get; init; } = TimeSpan.FromHours(1);
    // How long a claimable build waits for an indexer with free slots whose repository cache built it last. Idle indexers
    // claim at least every 5 seconds.
    public TimeSpan AffinityWindow { get; init; } = TimeSpan.FromSeconds(15);
    // Age after which cache purge feed entries are deleted; indexers whose position is older wipe their whole cache.
    public TimeSpan CachePurgeRetention { get; init; } = TimeSpan.FromDays(30);
    // The output revision builds target; only indexers advertising it claim them. Set when the installation runs an engine release
    // other than the pinned one. It is never below the oldest revision the pinned engine serves, or no new build could be served.
    public int OutputRevision { get; init; } = EngineCompatibility.OutputRevision;
    public void Validate()
    {
        if (Lease < TimeSpan.FromSeconds(30) || Lease > TimeSpan.FromHours(1) || MaximumAttempts is < 1 or > 10
            || ValidationLease < TimeSpan.FromSeconds(5) || ValidationLease > TimeSpan.FromMinutes(5)
            || ReclaimGrace < TimeSpan.Zero || ReclaimGrace > TimeSpan.FromDays(1) || OrphanGrace < TimeSpan.Zero || OrphanGrace > TimeSpan.FromDays(7)
            || AffinityWindow < TimeSpan.Zero || AffinityWindow > TimeSpan.FromMinutes(5)
            || CachePurgeRetention < TimeSpan.FromDays(1) || CachePurgeRetention > TimeSpan.FromDays(365) || OutputRevision < EngineCompatibility.MinimumOutputRevision)
            throw new InvalidOperationException("Invalid attempt/lease limits, completion validation, storage sweep, affinity, cache purge timings or output revision.");
    }
}
