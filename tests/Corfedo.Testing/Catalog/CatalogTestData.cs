using System.Globalization;
using Corfedo.Testing.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.System;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Testing.Catalog;

public static class CatalogTestData
{
    public static Repository NewRepository(Guid tenant, string external = "42") => new()
    {
        TenantId = tenant, ForgeOrigin = "https://github.com", ExternalRepositoryId = external,
        CurrentName = "corfedo/" + external, CloneUrl = "https://github.com/corfedo/" + external + ".git"
    };
    /// <summary>Adds a repository and records it in the tenant's catalogue as the catalogue's writers do, without their event.</summary>
    public static async Task<long> AddRepositoryAsync(IdentityFixture identity, Guid? tenant = null, string external = "42")
    {
        await using var db = identity.TenantDb(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var repository = NewRepository(tenant ?? identity.Tenant, external);
        db.Add(repository); await db.SaveChangesAsync();
        await RecordChangeAsync(db, repository.TenantId, repository.RepositoryId);
        await transaction.CommitAsync();
        return repository.RepositoryId;
    }
    /// <summary>
    /// Records a change of the repository in the tenant's catalogue in the context's open transaction, as the catalogue's writers do,
    /// without their event: advances the catalogue revision and writes the change-feed row.
    /// </summary>
    public static Task RecordChangeAsync(CorfedoDbContext db, Guid tenant, long repository) => RecordChangesAsync(db, tenant, [repository]);

    /// <summary>
    /// Records changes of the tenant's repositories as <see cref="RecordChangeAsync"/> does: one catalogue revision for all of them and a
    /// change-feed row per repository.
    /// </summary>
    public static async Task RecordChangesAsync(CorfedoDbContext db, Guid tenant, IReadOnlyCollection<long> repositories)
    {
        if (repositories.Count == 0) return;
        string[] keys = [.. repositories.Distinct().Select(x => x.ToString(CultureInfo.InvariantCulture))];
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH revision AS (
                INSERT INTO catalog.tenant_catalogue ("TenantId", "Revision") VALUES ({tenant}, 1)
                ON CONFLICT ("TenantId") DO UPDATE SET "Revision" = catalog.tenant_catalogue."Revision" + 1
                RETURNING "Revision")
            INSERT INTO system.change_feed ("Kind", "TenantId", "Key", "Revision")
            SELECT {(short)ChangeKind.Catalogue}, {tenant}, key, "Revision" FROM revision, unnest({keys}) AS key
            """);
    }

    /// <summary>
    /// Records changes of the tenant's saved contexts in the context's open transaction, as the catalogue's writers do: raises the revision
    /// of each context whose membership changed when <paramref name="membership"/> is set, advances the catalogue revision once and writes a
    /// change-feed row per context.
    /// </summary>
    public static async Task RecordContextChangesAsync(CorfedoDbContext db, Guid tenant, IReadOnlyCollection<Guid> contexts, bool membership = false)
    {
        if (contexts.Count == 0) return;
        Guid[] ids = [.. contexts.Distinct()];
        if (membership)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE catalog.saved_contexts SET "Revision" = "Revision" + 1 WHERE "TenantId" = {tenant} AND "ContextId" = ANY({ids})
                """);
        string[] keys = [.. ids.Select(x => x.ToString("D"))];
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH revision AS (
                INSERT INTO catalog.tenant_catalogue ("TenantId", "Revision") VALUES ({tenant}, 1)
                ON CONFLICT ("TenantId") DO UPDATE SET "Revision" = catalog.tenant_catalogue."Revision" + 1
                RETURNING "Revision")
            INSERT INTO system.change_feed ("Kind", "TenantId", "Key", "Revision")
            SELECT {(short)ChangeKind.SavedContext}, {tenant}, key, "Revision" FROM revision, unnest({keys}) AS key
            """);
    }
}
