using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Repositories.Catalogue;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Repositories.Contexts;

/// <summary>
/// Creates, changes and deletes saved contexts. Each write locks the owner (the member's membership row, or the workspace's tenant row) so
/// name and count checks hold until commit, and requires the permission that manages contexts of that owner. Only workspace contexts are
/// audited; personal contexts are private preferences like search history. Every change advances the context's revision and is recorded in
/// the tenant's catalogue (<see cref="RepositoryCatalogue"/>), which tenant authorization follows.
/// </summary>
public sealed class SavedContextWriteHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, TimeProvider time,
    AuditLog audit, AuditSource source)
    : IOperationHandler<CreateSavedContextRequest, CreateSavedContextResponse>, IOperationHandler<ChangeSavedContextRequest, ChangeSavedContextResponse>,
        IOperationHandler<DeleteSavedContextRequest, DeleteSavedContextResponse>
{
    public async ValueTask<CreateSavedContextResponse> Handle(CreateSavedContextRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        Guid? owner = request.Owner == SavedContextOwner.Personal ? caller.ActorId : null;
        await LockOwnerAsync(owner, request.Owner, cancellationToken);
        var count = await db.SavedRepositoryContexts.CountAsync(x => x.ActorId == owner, cancellationToken);
        if (request.Owner == SavedContextOwner.Personal && count >= SavedContextRules.MaximumPersonal)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A member keeps at most {SavedContextRules.MaximumPersonal} personal contexts.");
        if (request.Owner == SavedContextOwner.Workspace && count >= SavedContextRules.MaximumWorkspace)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A workspace keeps at most {SavedContextRules.MaximumWorkspace} workspace contexts.");
        await RequireUniqueNameAsync(owner, request.Name, null, cancellationToken);
        await RequireReadableAsync(request.RepositoryIds, cancellationToken);
        var now = time.GetUtcNow();
        var context = new SavedRepositoryContext
        {
            ContextId = Guid.NewGuid(), TenantId = caller.TenantId, ActorId = owner, Name = request.Name, Description = request.Description,
            CreatedAt = now, ChangedAt = now
        };
        db.SavedRepositoryContexts.Add(context);
        await RepositoryCatalogue.ContextsChangedAsync(db, caller.TenantId, [context.ContextId], cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        db.SavedContextRepositories.AddRange(request.RepositoryIds.Select(id => new SavedContextRepository
            { TenantId = caller.TenantId, ContextId = context.ContextId, RepositoryId = id }));
        if (owner is null) audit.Append(db, source, AuditActions.SavedContextCreated.For(Subject(context)).WithTime(now));
        await db.SaveChangesAsync(cancellationToken);
        var summary = await SummaryAsync(context, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Context = summary };
    }

    public async ValueTask<ChangeSavedContextResponse> Handle(ChangeSavedContextRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var context = await LockAsync(request.ContextId, request.Revision, cancellationToken);
        var name = request.Name ?? context.Name;
        // The resulting name follows the current rules, so a stored context named "global" changes only with a new name.
        SavedContextRules.Name(name);
        var description = request.Description is null ? context.Description : request.Description.Length == 0 ? null : request.Description;
        var renamed = name != context.Name;
        if (renamed && !name.Equals(context.Name, StringComparison.OrdinalIgnoreCase))
            await RequireUniqueNameAsync(context.ActorId, name, context.ContextId, cancellationToken);
        await RequireReadableAsync(request.Add, cancellationToken);
        var current = await db.SavedContextRepositories.Where(x => x.ContextId == context.ContextId).ToListAsync(cancellationToken);
        var inaccessible = new HashSet<long>();
        if (request.RemoveInaccessible)
        {
            long[] ids = [.. current.Select(x => x.RepositoryId)];
            var readable = await authorization.Repositories(RepositoryPermissions.MetadataRead).Where(x => ids.Contains(x.RepositoryId))
                .Select(x => x.RepositoryId).ToListAsync(cancellationToken);
            inaccessible = [.. ids.Except(readable)];
        }

        var removed = current.Where(x => request.Remove.Contains(x.RepositoryId) || inaccessible.Contains(x.RepositoryId)).ToArray();
        long[] added = [.. request.Add.Except(current.Select(x => x.RepositoryId))];
        if (current.Count - removed.Length + added.Length > SavedContextRules.MaximumRepositories)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A context holds at most {SavedContextRules.MaximumRepositories} repositories.");
        var described = description != context.Description;
        if (renamed || described || removed.Length + added.Length > 0)
        {
            var now = time.GetUtcNow();
            var detail = new SavedContextChangedDetail
            {
                Name = renamed ? new() { From = context.Name, To = name } : null, DescriptionChanged = described,
                RepositoriesAdded = added.Length, RepositoriesRemoved = removed.Length
            };
            // Name and description changes advance the revision too, so a stale revision never overwrites them.
            context.Name = name;
            context.Description = description;
            context.ChangedAt = now;
            context.Revision = checked(context.Revision + 1);
            await db.SaveChangesAsync(cancellationToken);
            db.SavedContextRepositories.RemoveRange(removed);
            db.SavedContextRepositories.AddRange(added.Select(id => new SavedContextRepository
                { TenantId = caller.TenantId, ContextId = context.ContextId, RepositoryId = id }));
            if (context.ActorId is null) audit.Append(db, source, AuditActions.SavedContextChanged.For(Subject(context), detail).WithTime(now));
            await RepositoryCatalogue.ContextsChangedAsync(db, caller.TenantId, [context.ContextId], cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }

        var summary = await SummaryAsync(context, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Context = summary };
    }

    public async ValueTask<DeleteSavedContextResponse> Handle(DeleteSavedContextRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var context = await LockAsync(request.ContextId, request.Revision, cancellationToken);
        await db.SavedContextRepositories.Where(x => x.ContextId == context.ContextId).ExecuteDeleteAsync(cancellationToken);
        await db.SavedRepositoryContexts.Where(x => x.ContextId == context.ContextId).ExecuteDeleteAsync(cancellationToken);
        if (context.ActorId is null) audit.Append(db, source, AuditActions.SavedContextDeleted.For(Subject(context)).WithTime(time.GetUtcNow()));
        await RepositoryCatalogue.ContextsChangedAsync(db, caller.TenantId, [context.ContextId], cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { ContextId = context.ContextId };
    }

    // The usable context at the expected revision, locked after its owner, with the permission that manages it.
    private async Task<SavedRepositoryContext> LockAsync(Guid contextId, long revision, CancellationToken cancellationToken)
    {
        var found = await SavedContextViews.FindAsync(db, caller.ActorId, contextId, cancellationToken);
        await LockOwnerAsync(found.ActorId, SavedContextViews.Owner(found), cancellationToken);
        var context = await db.SavedRepositoryContexts.FromSqlInterpolated(
                $"SELECT * FROM catalog.saved_contexts WHERE \"TenantId\" = {caller.TenantId} AND \"ContextId\" = {contextId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken) ?? throw new OperationFailure(FailureCode.NotFound, "The context does not exist.");
        if (context.Revision != revision) throw new OperationFailure(FailureCode.RevisionChanged, "The context changed. Reload it and try again.");
        return context;
    }

    // Serializes writes to one owner's contexts; inserting a context only takes a key-share lock on these rows.
    private async Task LockOwnerAsync(Guid? actor, SavedContextOwner owner, CancellationToken cancellationToken)
    {
        if (actor is { } member)
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM identity.memberships WHERE \"TenantId\" = {caller.TenantId} AND \"ActorId\" = {member} FOR NO KEY UPDATE", cancellationToken);
        else
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM identity.tenants WHERE \"TenantId\" = {caller.TenantId} FOR NO KEY UPDATE", cancellationToken);
        await authorization.RequireTenantAsync(SavedContextViews.Manage(owner), cancellationToken);
    }

    private async Task RequireUniqueNameAsync(Guid? owner, string name, Guid? except, CancellationToken cancellationToken)
    {
        var lower = name.ToLower();
        if (await db.SavedRepositoryContexts.AnyAsync(x => x.ActorId == owner && x.ContextId != except && x.Name.ToLower() == lower, cancellationToken))
            throw new OperationFailure(FailureCode.AlreadyExists, $"A context named \"{name}\" already exists.");
    }

    private async Task RequireReadableAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return;
        long[] requested = [.. ids];
        if (await authorization.Repositories(RepositoryPermissions.MetadataRead).CountAsync(x => requested.Contains(x.RepositoryId), cancellationToken) != requested.Length)
            throw new OperationFailure(FailureCode.NotFound, "A selected repository does not exist or is not readable.");
    }

    private async Task<SavedContextSummary> SummaryAsync(SavedRepositoryContext context, CancellationToken cancellationToken) =>
        (await SavedContextViews.SummariesAsync(db, authorization, [context], cancellationToken))[0];

    private static AuditRef Subject(SavedRepositoryContext context) => AuditRef.SavedContext(context.ContextId, context.Name);
}
