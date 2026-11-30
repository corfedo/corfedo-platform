using System.Data;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Repositories.Directory;
using Corfedo.Features.Sources.Connections;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Repositories.Catalogue;

public sealed class GetRepositoryHandler(CorfedoDbContext db, OperationAccess access) : IOperationHandler<GetRepositoryRequest, GetRepositoryResponse>
{
    public async ValueTask<GetRepositoryResponse> Handle(GetRepositoryRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var repository = await db.Repositories.AsNoTracking()
            .SingleOrDefaultAsync(x => x.RepositoryId == request.RepositoryId && x.Lifecycle == RepositoryLifecycle.Active, cancellationToken)
            ?? throw new OperationFailure(FailureCode.PermissionDenied, "The repository is not available in this tenant.");
        var state = (await RepositoryDirectoryStatus.ReadAsync(db, repository.TenantId, [repository.RepositoryId], cancellationToken))[repository.RepositoryId];
        var permissions = access.Repository.Permissions;
        // The change check is indexing data, shown with the builds it leads to.
        var checks = permissions.HasFlag(RepositoryPermissions.IndexingRead);
        return new() { RepositoryId = repository.RepositoryId, Provider = SourceValues.Provider(repository.Provider), ForgeOrigin = repository.ForgeOrigin,
            Name = repository.CurrentName, IndexingEnabled = repository.IndexingEnabled, Archived = repository.Archived, Fork = repository.Fork,
            Public = repository.Visibility == RepositoryVisibility.Public, Revision = repository.Revision,
            WebUrl = ForgeWebUrls.Repository(repository.Provider, repository.ForgeOrigin, repository.CurrentName), Status = (RepositoryStatus)state.Status,
            Build = RepositoryDirectoryStatus.CurrentBuild(state), PublishedBuildId = state.ServingBuildId, PublishedCommit = state.PublishedCommit,
            PublishedCommitDate = state.PublishedCommitDate, PublishedRef = state.PublishedRef, PublishedAt = state.PublishedAt,
            FileWebUrl = ForgeWebUrls.File(repository.Provider, repository.ForgeOrigin, repository.CurrentName), Permissions = permissions,
            LastCheckedAt = checks ? state.LastCheckedAt : null, LastSeenCommit = checks ? state.LastSeenCommit : null,
            LastCheckFailure = checks && state.LastCheckFailure is { } failure ? SourceValues.Category((ForgeErrorCategory)failure) : null,
            LastCheckFailedAt = checks ? state.LastCheckFailedAt : null,
            FailedAtLatestCommit = checks && state.FailedAtLatestCommit, GoneSince = state.GoneSince };
    }
}
