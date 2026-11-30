using System.Security.Cryptography.X509Certificates;
using Corfedo.Contracts.Configuration;

namespace Corfedo.Identity.OAuth.ClientMetadata;

/// <summary>Fetching, caching and creation bounds for Client ID Metadata Documents (<c>Identity:OAuth:ClientMetadata</c>).</summary>
public sealed class ClientMetadataOptions : ISettings
{
    public static string Section => "Identity:OAuth:ClientMetadata";

    public bool Enabled { get; set; }
    /// <summary>Development only: fetch documents from loopback and private addresses.</summary>
    public bool AllowPrivateNetwork { get; set; }
    public int MaximumBytes { get; set; } = 5 * 1024;
    public TimeSpan FetchTimeout { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan MinimumCacheLifetime { get; set; } = TimeSpan.FromMinutes(1);
    public TimeSpan MaximumCacheLifetime { get; set; } = TimeSpan.FromHours(24);
    /// <summary>How long the token endpoint keeps using the last valid document when a refetch fails.</summary>
    public TimeSpan MaximumStaleness { get; set; } = TimeSpan.FromHours(24);
    public int FetchesPerHostPerMinute { get; set; } = 30;
    /// <summary>Previously unseen client IDs resolved per source address and per issuer process in one hour.</summary>
    public int NewClientsPerSourcePerHour { get; set; } = 20;
    public int NewClientsPerHour { get; set; } = 500;
    /// <summary>Previously unseen client IDs resolved by all issuers of the installation in one hour.</summary>
    public int NewClientsPerInstallationPerHour { get; set; } = 2000;
    /// <summary>Maintenance deletes unreferenced applications not resolved for this long; longer than the maximum cache lifetime.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(30);
    /// <summary>Development only: certificate roots trusted in addition to the system roots.</summary>
    public X509Certificate2Collection? TrustedRoots { get; set; }

    public void Validate()
    {
        if (MaximumBytes is < 1 or > 64 * 1024 || FetchTimeout <= TimeSpan.Zero || FetchTimeout > TimeSpan.FromSeconds(30)
            || MinimumCacheLifetime <= TimeSpan.Zero || MaximumCacheLifetime < MinimumCacheLifetime || MaximumStaleness < TimeSpan.Zero
            || FetchesPerHostPerMinute < 1 || NewClientsPerSourcePerHour < 1 || NewClientsPerHour < 1 || NewClientsPerInstallationPerHour < 1)
            throw new InvalidOperationException("Client metadata limits are outside their supported bounds.");
        // Retirement relies on clients in use being refetched, and so marked as resolved, within the retention period.
        if (Retention <= MaximumCacheLifetime)
            throw new InvalidOperationException("The client metadata retention must exceed the maximum cache lifetime.");
    }

    /// <summary>Private-network documents and additional trusted roots are development options.</summary>
    public void ValidateEnvironment(bool development)
    {
        if (!development && (AllowPrivateNetwork || TrustedRoots is { Count: > 0 }))
            throw new InvalidOperationException("Private-network client metadata documents and additional trusted roots are allowed only in development.");
    }
}
