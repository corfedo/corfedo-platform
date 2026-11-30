using Corfedo.Data.Context;
using Corfedo.Runtime.Persistence.Storage;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Testing.Storage;

/// <summary>
/// Stores the installation's storage claim directly, for fixtures whose namespace already holds the marker of <c>identity</c>; this is
/// not the deployment's configuration command. <c>db</c> needs a credential that may write <c>system.shared_storage</c>.
/// </summary>
public static class SharedStorageClaims
{
    /// <summary>An active claim of <paramref name="options"/>'s namespace by <paramref name="identity"/>; an existing claim is replaced.</summary>
    public static Task ActivateAsync(CorfedoDbContext db, StorageOptions options, Guid identity, CancellationToken cancellationToken = default) =>
        StoreAsync(db, options, identity, active: true, cancellationToken);

    /// <summary>A pending claim, as a configuration leaves it when it stops before it completes.</summary>
    public static Task PendAsync(CorfedoDbContext db, StorageOptions options, Guid identity, CancellationToken cancellationToken = default) =>
        StoreAsync(db, options, identity, active: false, cancellationToken);

    private static Task StoreAsync(CorfedoDbContext db, StorageOptions options, Guid identity, bool active, CancellationToken cancellationToken)
    {
        var target = options.Target();
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO system.shared_storage ("Id", "Identity", "Driver", "Endpoint", "Location", "Prefix", "ClaimedAt", "ActivatedAt")
            VALUES (1, {identity}, {target.Driver.ToString()}, {target.Endpoint}, {target.Location}, {target.Prefix}, now(), CASE WHEN {active} THEN now() END)
            ON CONFLICT ("Id") DO UPDATE SET "Identity" = EXCLUDED."Identity", "Driver" = EXCLUDED."Driver", "Endpoint" = EXCLUDED."Endpoint",
              "Location" = EXCLUDED."Location", "Prefix" = EXCLUDED."Prefix", "ClaimedAt" = EXCLUDED."ClaimedAt", "ActivatedAt" = EXCLUDED."ActivatedAt"
            """, cancellationToken);
    }
}
