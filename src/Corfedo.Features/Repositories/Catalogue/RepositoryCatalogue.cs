using System.Globalization;
using Corfedo.Contracts.Repositories;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Microsoft.EntityFrameworkCore;
using Corfedo.Runtime.Scheduling.Events;

namespace Corfedo.Features.Repositories.Catalogue;

/// <summary>
/// Records changes of a tenant's catalogue (its repositories' entries and its saved contexts) in the writer's transaction. Each call
/// advances the tenant's catalogue revision, which routing and authorization captures compare and whose row lock orders catalogue writers,
/// and records the change for processes that follow the change feed. Repository changes are also published as
/// <see cref="RepositoryCatalogueChanged"/> in the writer's transaction.
/// Writers call it where they write the change, before locks that come after the catalogue in their lock order.
/// </summary>
public static class RepositoryCatalogue
{
    /// <summary>The catalogue fields of a repository whose changes are announced, read before and after a change.</summary>
    public readonly record struct Entry
    {
        public string Name { get; init; }
        public bool IndexingEnabled { get; init; }
        public RepositoryLifecycle Lifecycle { get; init; }
        public RepositoryVisibility Visibility { get; init; }
        public bool Archived { get; init; }
        public bool Fork { get; init; }
        public DateTimeOffset? GoneSince { get; init; }

        public static Entry Of(Repository repository) => new()
        {
            Name = repository.CurrentName, IndexingEnabled = repository.IndexingEnabled, Lifecycle = repository.Lifecycle,
            Visibility = repository.Visibility, Archived = repository.Archived, Fork = repository.Fork, GoneSince = repository.GoneSince
        };

        /// <summary>The parts of the entry that differ in <paramref name="after"/>.</summary>
        public RepositoryCatalogueChanges Changes(Entry after) =>
            (Name != after.Name ? RepositoryCatalogueChanges.Name : 0)
            | (IndexingEnabled != after.IndexingEnabled ? RepositoryCatalogueChanges.Indexing : 0)
            | (Lifecycle != after.Lifecycle ? RepositoryCatalogueChanges.Lifecycle : 0)
            | (Visibility != after.Visibility ? RepositoryCatalogueChanges.Visibility : 0)
            | (Archived != after.Archived ? RepositoryCatalogueChanges.Archived : 0)
            | (Fork != after.Fork ? RepositoryCatalogueChanges.Fork : 0)
            | (GoneSince != after.GoneSince ? RepositoryCatalogueChanges.Presence : 0);
    }

    /// <summary>
    /// Records changes of the tenant's repositories: one catalogue revision for all of them, a change entry and an event per repository.
    /// Repositories without changes are left out; nothing is recorded when none changed.
    /// </summary>
    public static async Task RepositoriesChangedAsync(CorfedoDbContext db, PlatformEvents events, Guid tenantId,
        IEnumerable<(long RepositoryId, RepositoryCatalogueChanges Changes)> changes, CancellationToken cancellationToken)
    {
        var changed = changes.Where(x => x.Changes != RepositoryCatalogueChanges.None).ToArray();
        if (changed.Length == 0) return;
        var revision = await AdvanceAsync(db, tenantId, cancellationToken);
        foreach (var (repositoryId, change) in changed)
        {
            ChangeFeed.Record(db, ChangeKind.Catalogue, tenantId, repositoryId.ToString(CultureInfo.InvariantCulture), revision);
            await events.PublishAsync(db, new RepositoryCatalogueChanged { TenantId = tenantId, RepositoryId = repositoryId, Changes = change }, cancellationToken);
        }
    }

    /// <summary>Records a change of one repository; see <see cref="RepositoriesChangedAsync"/>.</summary>
    public static Task RepositoryChangedAsync(CorfedoDbContext db, PlatformEvents events, Guid tenantId, long repositoryId,
        RepositoryCatalogueChanges changes, CancellationToken cancellationToken) =>
        RepositoriesChangedAsync(db, events, tenantId, [(repositoryId, changes)], cancellationToken);

    /// <summary>Records that the tenant's saved contexts were created, changed or deleted: one catalogue revision and a change entry per
    /// context.</summary>
    public static async Task ContextsChangedAsync(CorfedoDbContext db, Guid tenantId, IEnumerable<Guid> contextIds, CancellationToken cancellationToken)
    {
        var changed = contextIds.Distinct().ToArray();
        if (changed.Length == 0) return;
        var revision = await AdvanceAsync(db, tenantId, cancellationToken);
        foreach (var contextId in changed) ChangeFeed.Record(db, ChangeKind.SavedContext, tenantId, contextId, revision);
    }

    // Increments in one statement, so concurrent writers of different repositories each commit their own increment.
    private static async Task<long> AdvanceAsync(CorfedoDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<long>($"""
            INSERT INTO catalog.tenant_catalogue ("TenantId", "Revision") VALUES ({tenantId}, 1)
            ON CONFLICT ("TenantId") DO UPDATE SET "Revision" = catalog.tenant_catalogue."Revision" + 1
            RETURNING "Revision" AS "Value"
            """).ToArrayAsync(cancellationToken)).Single();
}
