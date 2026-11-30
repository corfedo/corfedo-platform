using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Corfedo.Testing.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Testing.Application.Persistence;

public static class ReadStateTestSupport
{
    // The repository fields whose changes the catalogue's writers record.
    private static readonly string[] CatalogueProperties = [nameof(Repository.CurrentName), nameof(Repository.Provider), nameof(Repository.ForgeOrigin),
        nameof(Repository.IndexingEnabled), nameof(Repository.Lifecycle), nameof(Repository.Archived), nameof(Repository.Fork), nameof(Repository.Visibility),
        nameof(Repository.GoneSince)];

    /// <summary>
    /// Saves the tracked changes with the change-feed rows their writers record: authority rows whose revision the test advanced, and the
    /// catalogue's repositories, saved contexts and context memberships, which advance the tenant's catalogue revision as the catalogue's
    /// writers do (<c>RepositoryCatalogue</c>). A context whose membership changed gets a new revision.
    /// </summary>
    public static async Task SaveAuthorityAsync(this CorfedoDbContext db)
    {
        foreach (var entry in db.ChangeTracker.Entries().Where(x => x.State == EntityState.Modified).ToArray())
            switch (entry.Entity)
            {
                case TenantAccessState access:
                    ChangeFeed.Record(db, ChangeKind.TenantAccess, access.TenantId, (string?)null, access.Revision);
                    break;
                case AuthenticationSession session:
                    ChangeFeed.Record(db, ChangeKind.SessionSecurity, null, session.SessionId, session.Revision);
                    break;
                case Actor actor:
                    ChangeFeed.Record(db, ChangeKind.ActorSecurity, null, actor.ActorId, actor.SecurityRevision);
                    break;
                case SignInConnection connection:
                    ChangeFeed.Record(db, ChangeKind.ConnectionConfiguration, connection.TenantId, connection.ConnectionId, connection.Revision);
                    break;
                case ServingPolicyState policy:
                    ChangeFeed.Record(db, ChangeKind.ServingPolicy, null, (string?)null, policy.Revision);
                    break;
                case EngineNode node:
                    ChangeFeed.Record(db, ChangeKind.Node, null, node.NodeId, node.AuthorityRevision);
                    break;
                case TenantRoutingState routing:
                    ChangeFeed.Record(db, ChangeKind.Routing, routing.TenantId, (string?)null, routing.Revision);
                    break;
            }
        Repository[] repositories = [.. db.ChangeTracker.Entries<Repository>().Where(x => x.State == EntityState.Added
            || x.State == EntityState.Modified && CatalogueProperties.Any(property => x.Property(property).IsModified)).Select(x => x.Entity)];
        var contexts = db.ChangeTracker.Entries<SavedRepositoryContext>().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Select(x => (x.Entity.TenantId, x.Entity.ContextId)).ToHashSet();
        var untracked = new HashSet<(Guid TenantId, Guid ContextId)>();
        foreach (var key in db.ChangeTracker.Entries<SavedContextRepository>().Where(x => x.State is EntityState.Added or EntityState.Deleted)
                     .Select(x => (x.Entity.TenantId, x.Entity.ContextId)).Distinct().ToArray())
        {
            var context = db.ChangeTracker.Entries<SavedRepositoryContext>().SingleOrDefault(x => (x.Entity.TenantId, x.Entity.ContextId) == key);
            if (context is null) untracked.Add(key);
            else if (context.State is EntityState.Unchanged or EntityState.Modified) context.Entity.Revision++;
            contexts.Add(key);
        }
        await using var transaction = db.Database.CurrentTransaction is null && (repositories.Length > 0 || contexts.Count > 0)
            ? await db.Database.BeginTransactionAsync() : null;
        await db.SaveChangesAsync();
        foreach (var tenant in repositories.GroupBy(x => x.TenantId))
            await CatalogTestData.RecordChangesAsync(db, tenant.Key, [.. tenant.Select(x => x.RepositoryId)]);
        foreach (var tenant in untracked.GroupBy(x => x.TenantId))
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE catalog.saved_contexts SET "Revision" = "Revision" + 1 WHERE "TenantId" = {tenant.Key} AND "ContextId" = ANY({tenant.Select(x => x.ContextId).ToArray()})
                """);
        foreach (var tenant in contexts.GroupBy(x => x.TenantId))
            await CatalogTestData.RecordContextChangesAsync(db, tenant.Key, [.. tenant.Select(x => x.ContextId)]);
        if (transaction is not null) await transaction.CommitAsync();
    }
}
