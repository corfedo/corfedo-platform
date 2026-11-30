using Corfedo.Contracts.Configuration;

namespace Corfedo.Features.Search.State;

/// <summary>Limits of the Gateway routing view and of the per-tenant routing captures read from it, bound from configuration
/// <c>Search:Routing</c>.</summary>
public sealed record RoutingStoreOptions : ISettings
{
    public static string Section => "Search:Routing";

    public long MaximumBytes { get; init; } = 256L * 1024 * 1024;
    public TimeSpan RebuildTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public void Validate()
    {
        if (MaximumBytes is < 1024 * 1024 or > 256L * 1024 * 1024 || RebuildTimeout < TimeSpan.FromSeconds(1) || RebuildTimeout > TimeSpan.FromSeconds(60))
            throw new InvalidOperationException("Routing requires finite memory and rebuild time limits.");
    }
}
