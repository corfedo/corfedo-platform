using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai;

/// <summary>
/// Serializes a tenant's AI configuration writers, so rules that span providers, prices, profiles and spending limits (a priced model
/// for every selection while limits or a cost cap apply) hold under concurrency. Run starts take it shared and see one consistent
/// configuration.
/// </summary>
internal static class AiConfigurationLock
{
    public static Task AcquireAsync(CorfedoDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({Key(tenantId)}, 0))", cancellationToken);

    public static Task AcquireSharedAsync(CorfedoDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock_shared(hashtextextended({Key(tenantId)}, 0))", cancellationToken);

    private static string Key(Guid tenantId) => "ai-configuration:" + tenantId.ToString("N");
}
