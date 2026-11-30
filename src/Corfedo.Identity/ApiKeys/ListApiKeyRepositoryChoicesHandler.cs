using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Identity.ClientConnections;
using Microsoft.EntityFrameworkCore;
using System.Data;

namespace Corfedo.Identity.ApiKeys;

public sealed class ListApiKeyRepositoryChoicesHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller)
    : IOperationHandler<ListApiKeyRepositoryChoicesRequest, ListApiKeyRepositoryChoicesResponse>
{
    public async ValueTask<ListApiKeyRepositoryChoicesResponse> Handle(ListApiKeyRepositoryChoicesRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var (target, visible) = await ApiKeyRepositoryTarget.ResolveAsync(db, authorization, caller, request.ActorId, cancellationToken);
        var page = await ConnectionRepositorySelection.ListAsync(db, caller.TenantId, target, request.Capabilities, request.Query, request.Cursor, visible,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Repositories = Array.AsReadOnly(page.Repositories.Select(x => new ApiKeyRepositoryChoice
            { RepositoryId = x.RepositoryId, Name = x.Name }).ToArray()), NextCursor = page.NextCursor, HiddenRepositoryCount = page.HiddenRepositoryCount };
    }
}

public sealed class CheckApiKeyRepositoriesHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller)
    : IOperationHandler<CheckApiKeyRepositoriesRequest, CheckApiKeyRepositoriesResponse>
{
    public async ValueTask<CheckApiKeyRepositoriesResponse> Handle(CheckApiKeyRepositoriesRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var (target, visible) = await ApiKeyRepositoryTarget.ResolveAsync(db, authorization, caller, request.ActorId, cancellationToken);
        var available = await ConnectionRepositorySelection.AvailableAsync(db, caller.TenantId, target, request.Capabilities, request.RepositoryIds, visible,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { UnavailableRepositoryIds = Array.AsReadOnly(request.RepositoryIds.Where(x => !available.Contains(x)).ToArray()) };
    }
}

/// <summary>The actor a key's repositories are chosen for: the caller, or a service account the caller manages.</summary>
internal static class ApiKeyRepositoryTarget
{
    /// <summary>The target actor and, for another actor's key, the repositories whose names the caller may see.</summary>
    public static async Task<(Guid Target, IQueryable<RepositoryAccessSnapshot>? Visible)> ResolveAsync(CorfedoDbContext db, IApplicationAccess authorization,
        ICurrentActor caller, Guid? actorId, CancellationToken cancellationToken)
    {
        var target = actorId ?? caller.ActorId;
        var ownUser = target == caller.ActorId && await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .AnyAsync(x => x.ActorId == target && x.Kind == ActorKind.User, cancellationToken);
        if (ownUser) return (target, null);
        await authorization.RequireTenantAsync(TenantPermissions.ServiceAccountsWrite, cancellationToken);
        if (!await db.ServiceAccounts.AsNoTracking().AnyAsync(x => x.ActorId == target, cancellationToken))
            throw new OperationFailure(FailureCode.NotFound, "The service account does not exist.");
        return (target, authorization.Repositories(RepositoryPermissions.MetadataRead));
    }
}
