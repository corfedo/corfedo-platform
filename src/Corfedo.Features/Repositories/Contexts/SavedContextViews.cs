using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Repositories.Contexts;

/// <summary>
/// The caller's view of saved contexts: its personal contexts and the workspace contexts, with repository counts limited to repositories
/// the caller can read. Another member's personal context does not exist for the caller.
/// </summary>
internal static class SavedContextViews
{
    public static IQueryable<SavedRepositoryContext> Usable(CorfedoDbContext db, Guid actor) =>
        db.SavedRepositoryContexts.Where(x => x.ActorId == actor || x.ActorId == null);

    public static SavedContextOwner Owner(SavedRepositoryContext context) => context.ActorId is null ? SavedContextOwner.Workspace : SavedContextOwner.Personal;

    // The permission that creates, changes and deletes contexts of this owner.
    public static TenantPermissions Manage(SavedContextOwner owner) =>
        owner == SavedContextOwner.Personal ? TenantPermissions.SavedContextsWrite : TenantPermissions.WorkspaceContextsWrite;

    public static async Task<SavedRepositoryContext> FindAsync(CorfedoDbContext db, Guid actor, Guid contextId, CancellationToken cancellationToken) =>
        await Usable(db, actor).AsNoTracking().SingleOrDefaultAsync(x => x.ContextId == contextId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The context does not exist.");

    // Members of the given contexts the caller can read, by context; every member ID is checked in one permission query.
    public static async Task<(ILookup<Guid, long> Members, HashSet<long> Readable)> MembersAsync(CorfedoDbContext db, IApplicationAccess authorization,
        Guid[] contextIds, CancellationToken cancellationToken)
    {
        var members = (await db.SavedContextRepositories.AsNoTracking().Where(x => contextIds.Contains(x.ContextId))
            .Select(x => new { x.ContextId, x.RepositoryId }).ToListAsync(cancellationToken)).ToLookup(x => x.ContextId, x => x.RepositoryId);
        long[] ids = [.. members.SelectMany(x => x).Distinct()];
        var readable = ids.Length == 0 ? [] : (await authorization.Repositories(RepositoryPermissions.MetadataRead).Where(x => ids.Contains(x.RepositoryId))
            .Select(x => x.RepositoryId).ToListAsync(cancellationToken)).ToHashSet();
        return (members, readable);
    }

    public static async Task<SavedContextSummary[]> SummariesAsync(CorfedoDbContext db, IApplicationAccess authorization,
        IReadOnlyList<SavedRepositoryContext> contexts, CancellationToken cancellationToken)
    {
        var permissions = (await authorization.RequireTenantAsync(TenantPermissions.SavedContextsRead, cancellationToken)).Permissions;
        var (members, readable) = await MembersAsync(db, authorization, [.. contexts.Select(x => x.ContextId)], cancellationToken);
        return [.. contexts.Select(context =>
        {
            var owner = Owner(context);
            var manageable = (permissions & Manage(owner)) != 0;
            var all = members[context.ContextId].ToArray();
            var count = all.Count(readable.Contains);
            return new SavedContextSummary
            {
                ContextId = context.ContextId, Name = context.Name, Description = context.Description, Owner = owner, Revision = context.Revision,
                CreatedAt = context.CreatedAt, ChangedAt = context.ChangedAt, RepositoryCount = count,
                // Other members learn nothing about repositories they cannot read.
                InaccessibleCount = manageable ? all.Length - count : null, Manageable = manageable
            };
        })];
    }

    // Personal contexts first, then by name case-insensitively, then ordinally.
    public static IEnumerable<SavedRepositoryContext> Ordered(IEnumerable<SavedRepositoryContext> contexts) =>
        contexts.OrderBy(x => x.ActorId is null).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Name, StringComparer.Ordinal);
}
