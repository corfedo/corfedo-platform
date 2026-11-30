using System.Net;
using System.Threading.RateLimiting;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.OAuth.ClientMetadata;

/// <summary>
/// Bounds the resolution of client IDs without an application row, before anything is fetched or written: fixed one-hour windows per
/// source address and per issuer process in memory, then an installation-wide window in the database that every issuer replica shares.
/// </summary>
public sealed class NewClientLimits(ClientMetadataOptions options) : IDisposable
{
    private readonly PartitionedRateLimiter<string> _process = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<string, string>(source => RateLimitPartition.GetFixedWindowLimiter(source,
            _ => new FixedWindowRateLimiterOptions { PermitLimit = options.NewClientsPerSourcePerHour, Window = TimeSpan.FromHours(1), QueueLimit = 0 })),
        PartitionedRateLimiter.Create<string, string>(_ => RateLimitPartition.GetFixedWindowLimiter("",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = options.NewClientsPerHour, Window = TimeSpan.FromHours(1), QueueLimit = 0 })));

    public async Task<bool> AdmitAsync(CorfedoDbContext db, IPAddress? source, CancellationToken cancellationToken)
    {
        using (var lease = _process.AttemptAcquire(source?.ToString() ?? ""))
            if (!lease.IsAcquired) return false;
        // One conditional upsert per new client: concurrent issuers cannot push the window past the limit. The database clock defines
        // the window, so replica clock offsets do not split it.
        var admitted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO oauth.client_registration_windows AS w ("WindowStart", "Count") VALUES (date_trunc('hour', clock_timestamp()), 1)
            ON CONFLICT ("WindowStart") DO UPDATE SET "Count" = w."Count" + 1 WHERE w."Count" < {options.NewClientsPerInstallationPerHour}
            """, cancellationToken);
        return admitted == 1;
    }

    public void Dispose() => _process.Dispose();
}
