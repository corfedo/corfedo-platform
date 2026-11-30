using Corfedo.Contracts.Authorization;
using System.Data;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Features.Search.State;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Paging;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Repositories.Catalogue;

public sealed class ListRepositoriesHandler(ReadAuthority reader) : IOperationHandler<ListRepositoriesRequest, ListRepositoriesResponse>
{
    public async ValueTask<ListRepositoriesResponse> Handle(ListRepositoriesRequest request, CancellationToken cancellationToken)
    {
        var after = KeysetPosition<long>.ReadUnkeyed(request.Cursor, Listing, "");
        var (rows, routes) = await reader.ListPermittedAsync(RepositoryPermissions.MetadataRead, after?.Id, request.Limit + 1, cancellationToken);
        return new() { Repositories = Array.AsReadOnly(rows.Take(request.Limit).Select(x => new RepositoryListing { RepositoryId = x.Repository.RepositoryId,
                Name = Search.Scope.RepositoryScopeResolution.CanonicalName(x.Repository.ForgeOrigin, x.Repository.Name),
                Revision = routes.Repositories.GetValueOrDefault(x.Repository.RepositoryId)?.Serving?.Commit,
                CommittedAt = routes.Repositories.GetValueOrDefault(x.Repository.RepositoryId)?.Serving?.CommittedAt, Permissions = x.Permissions }).ToArray()),
            NextCursor = rows.Count > request.Limit ? KeysetPosition<long>.WriteUnkeyed(rows[request.Limit - 1].Repository.RepositoryId, Listing, "") : null };
    }

    private const string Listing = "catalog-repositories";
}

public sealed class GetIndexConfigurationHandler(CorfedoDbContext db)
    : IOperationHandler<GetIndexConfigurationRequest, GetIndexConfigurationResponse>
{
    public async ValueTask<GetIndexConfigurationResponse> Handle(GetIndexConfigurationRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var configuration = await db.RepositoryIndexConfigurations.AsNoTracking().SingleAsync(x => x.RepositoryId == request.RepositoryId, cancellationToken);
        return new() { Configuration = IndexConfigurationValues.Snapshot(configuration) };
    }
}

public sealed class UpdateIndexConfigurationHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation, AuditLog audit,
    AuditSource source)
    : IOperationHandler<UpdateIndexConfigurationRequest, UpdateIndexConfigurationResponse>
{
    public async ValueTask<UpdateIndexConfigurationResponse> Handle(UpdateIndexConfigurationRequest request, CancellationToken cancellationToken)
    {
        var input = request.Canonicalize();
        var authority = invocation;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireAsync(db, authority.TenantId, cancellationToken);
        var repository = await RepositoryLock.AcquireAsync(db, authority.TenantId, input.RepositoryId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var configuration = await db.RepositoryIndexConfigurations.SingleAsync(x => x.RepositoryId == input.RepositoryId, cancellationToken);
        if (configuration.Revision != input.ExpectedRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "Index configuration changed. Reload before editing.");
        var detail = new RepositoryConfigurationChangedDetail
        {
            RefSelector = AuditChange.Of(configuration.RefSelector, input.RefSelector),
            Settings = IndexConfigurationValues.ChangedSettings(IndexConfigurationValues.Read(configuration.Settings), input.Settings)
        };
        configuration.RefSelector = input.RefSelector;
        configuration.Settings = IndexConfigurationValues.Store(input.Settings);
        configuration.SettingsHash = BuildInputs.Settings(input.Settings);
        configuration.Revision = checked(configuration.Revision + 1);
        audit.Append(db, source, AuditActions.RepositoryConfigurationChanged.For(AuditRef.Repository(input.RepositoryId, repository?.CurrentName), detail));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Configuration = IndexConfigurationValues.Snapshot(configuration) };
    }
}
