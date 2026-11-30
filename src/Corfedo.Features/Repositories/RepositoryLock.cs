using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Repositories;

public static class RepositoryLock
{
    public static Task<Repository[]> AcquireForgePageAsync(CorfedoDbContext db, Guid? tenant, ForgeProvider provider, string origin,
        string[] externalIds, CancellationToken cancellationToken) =>
        db.Repositories.FromSqlInterpolated($"""
                SELECT * FROM catalog.repositories
                WHERE "TenantId" = {tenant} AND "Provider" = {(int)provider} AND "ForgeOrigin" = {origin}
                    AND "ExternalRepositoryId" = ANY({externalIds})
                ORDER BY "RepositoryId" FOR UPDATE
                """)
            .ToArrayAsync(cancellationToken);

    public static Task<Repository?> AcquireAsync(CorfedoDbContext db, Guid? tenant, long repository, CancellationToken cancellationToken) =>
        db.Repositories.FromSqlInterpolated($"""
                SELECT * FROM catalog.repositories WHERE "TenantId" = {tenant} AND "RepositoryId" = {repository} FOR UPDATE
                """)
            .SingleOrDefaultAsync(cancellationToken);

    /// <summary>
    /// The exclusive lock without waiting: fails with PostgreSQL's lock-not-available error (55P03) while another transaction holds the row,
    /// for callers that must not wait behind it, such as a Corfedo Work expiry handler that already holds a later row.
    /// </summary>
    public static Task<Repository?> AcquireWithoutWaitingAsync(CorfedoDbContext db, Guid tenant, long repository,
        CancellationToken cancellationToken) =>
        db.Repositories.FromSqlInterpolated($"""
                SELECT * FROM catalog.repositories WHERE "TenantId" = {tenant} AND "RepositoryId" = {repository} FOR UPDATE NOWAIT
                """)
            .SingleOrDefaultAsync(cancellationToken);

    public static Task<Repository?> AcquireSharedAsync(CorfedoDbContext db, Guid tenant, long repository, CancellationToken cancellationToken) =>
        db.Repositories.FromSqlInterpolated($"""
                SELECT * FROM catalog.repositories WHERE "TenantId" = {tenant} AND "RepositoryId" = {repository} FOR SHARE
                """)
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Exclusive locks on up to <paramref name="limit"/> repositories of the tenant with IDs above <paramref name="after"/>, taken
    /// in ID order. Returns their IDs.
    /// </summary>
    public static Task<List<long>> AcquireNextAsync(CorfedoDbContext db, Guid tenant, long after, int limit, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<long>($"""
                SELECT "RepositoryId" AS "Value" FROM catalog.repositories
                WHERE "TenantId" = {tenant} AND "RepositoryId" > {after}
                ORDER BY "RepositoryId" LIMIT {limit} FOR UPDATE
                """)
            .ToListAsync(cancellationToken);

    /// <summary>Shared locks on several repositories, taken in ID order.</summary>
    public static Task<Repository[]> AcquireSharedAsync(CorfedoDbContext db, Guid tenant, long[] repositories,
        CancellationToken cancellationToken) =>
        db.Repositories.FromSqlInterpolated($"""
                SELECT * FROM catalog.repositories WHERE "TenantId" = {tenant} AND "RepositoryId" = ANY({repositories})
                ORDER BY "RepositoryId" FOR SHARE
                """)
            .AsNoTracking().ToArrayAsync(cancellationToken);
}
