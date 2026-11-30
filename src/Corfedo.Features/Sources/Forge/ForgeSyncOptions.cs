using Corfedo.Contracts.Configuration;
using Corfedo.Contracts.Sources;
using Corfedo.Data.Entities.Catalog;

namespace Corfedo.Features.Sources.Forge;

/// <summary>The shortest scheduled intervals the installation allows for one provider; each is one of the intervals a connection can
/// choose.</summary>
public sealed record ForgeSyncMinimums
{
    public TimeSpan ChangeCheck { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan Discovery { get; init; } = TimeSpan.FromHours(1);
}

/// <summary>Pull synchronization policy (configuration section <c>Sources:Forge:Sync</c>).</summary>
public sealed record ForgeSyncOptions : ISettings
{
    public static string Section => "Sources:Forge:Sync";

    // Bitbucket Cloud allows about 1,000 requests per hour per token, a fifth of the others; each checked repository costs two or three.
    private static readonly ForgeSyncMinimums Bitbucket = new() { ChangeCheck = TimeSpan.FromHours(1), Discovery = TimeSpan.FromHours(6) };

    /// <summary>Minimums by provider name (<c>GitHub</c>, <c>BitbucketCloud</c>, …); a provider without an entry uses the built-in default.</summary>
    public Dictionary<string, ForgeSyncMinimums> Providers { get; init; } = [];
    /// <summary>Sync stops spending while a bucket's observed remaining allowance is below this fraction of its limit, until its reset.</summary>
    public double Reserve { get; init; } = 0.2;
    /// <summary>One slice checks up to this many repositories or reads up to this many discovery pages, within the slice duration.</summary>
    public int RepositoriesPerSlice { get; init; } = 100;
    public int PagesPerSlice { get; init; } = 5;
    public TimeSpan SliceDuration { get; init; } = TimeSpan.FromMinutes(2);
    /// <summary>The wait after a provider failure that a later slice may resolve (network, invalid response).</summary>
    public TimeSpan FailureBackoff { get; init; } = TimeSpan.FromMinutes(5);

    public ForgeSyncMinimums Minimums(ForgeProvider provider) =>
        Providers.TryGetValue(provider.ToString(), out var configured) ? configured : provider == ForgeProvider.BitbucketCloud ? Bitbucket : new();

    public void Validate()
    {
        if (Providers.Any(x => !Enum.TryParse<ForgeProvider>(x.Key, out _) || !Allowed(SaveForgeConnectionSyncRequest.ChangeCheckIntervals, x.Value.ChangeCheck)
                || !Allowed(SaveForgeConnectionSyncRequest.DiscoveryIntervals, x.Value.Discovery))
            || Reserve is < 0 or >= 1 || RepositoriesPerSlice is < 1 or > 1000 || PagesPerSlice is < 1 or > 100
            || SliceDuration < TimeSpan.FromSeconds(10) || SliceDuration > TimeSpan.FromMinutes(10) || FailureBackoff < TimeSpan.Zero)
            throw new InvalidOperationException("Sources:Forge:Sync is invalid: provider minimums must be allowed intervals and limits must be in range.");
    }

    private static bool Allowed(IReadOnlyList<int> minutes, TimeSpan interval) => minutes.Any(x => TimeSpan.FromMinutes(x) == interval);
}
