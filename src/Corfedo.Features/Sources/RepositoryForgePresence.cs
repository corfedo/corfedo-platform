using Corfedo.Data.Context;
using Corfedo.Contracts.Repositories;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Repositories.Catalogue;
using Corfedo.Features.Sources.Forge;
using Microsoft.EntityFrameworkCore;
using Corfedo.Runtime.Scheduling.Events;

namespace Corfedo.Features.Sources;

/// <summary>
/// Whether a repository is still found on its forge. Each connection link carries a missing mark set by its own lookups; a repository
/// is gone when it has eligible links and every one of them is missing, since the latest mark. Only this type writes the marks and
/// <see cref="Repository.GoneSince"/>; every writer of connection links calls <see cref="UpdateAsync"/> in its transaction after saving
/// the links, holding the locks that keep other writers of those links out.
/// </summary>
internal static class RepositoryForgePresence
{
    /// <summary>
    /// Applies a lookup by forge ID through the link's connection: not found marks the link, finding the repository (with a revision,
    /// without commits or disabled) clears the mark, and any other answer, or none for a commit selector decided without the forge,
    /// keeps it.
    /// </summary>
    public static void Observe(RepositoryConnection link, ForgeRevisionResult? answer, DateTimeOffset now) => link.MissingSince = answer switch
    {
        { Missing: true } => link.MissingSince ?? now,
        { Revision: not null } or { Empty: true } or { Disabled: true } => null,
        _ => link.MissingSince
    };

    /// <summary>A listing through the link's connection contained the repository.</summary>
    public static void Listed(RepositoryConnection link) => link.MissingSince = null;

    /// <summary>
    /// Derives <see cref="Repository.GoneSince"/> of the repositories from their saved links and records the repositories whose presence
    /// changed in the tenant's catalogue; the caller saves the context.
    /// </summary>
    public static async Task UpdateAsync(CorfedoDbContext db, PlatformEvents events, Guid tenantId, long[] repositoryIds, CancellationToken cancellationToken)
    {
        if (repositoryIds.Length == 0) return;
        var changed = await db.Database.SqlQuery<long>($"""
            UPDATE catalog.repositories AS r SET "GoneSince" = derived."GoneSince"
            FROM (SELECT x."RepositoryId",
                         (SELECT CASE WHEN bool_and(l."MissingSince" IS NOT NULL) THEN max(l."MissingSince") END
                          FROM catalog.repository_connections AS l
                          WHERE l."TenantId" = x."TenantId" AND l."RepositoryId" = x."RepositoryId" AND l."Eligible") AS "GoneSince"
                  FROM catalog.repositories AS x WHERE x."TenantId" = {tenantId} AND x."RepositoryId" = ANY({repositoryIds})) AS derived
            WHERE r."TenantId" = {tenantId} AND r."RepositoryId" = derived."RepositoryId" AND r."GoneSince" IS DISTINCT FROM derived."GoneSince"
            RETURNING r."RepositoryId" AS "Value"
            """).ToArrayAsync(cancellationToken);
        await RepositoryCatalogue.RepositoriesChangedAsync(db, events, tenantId, changed.Order().Select(id => (id, RepositoryCatalogueChanges.Presence)),
            cancellationToken);
    }
}
