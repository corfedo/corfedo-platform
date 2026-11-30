using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Context;
using Corfedo.Features.Repositories.Directory;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Repositories.Contexts;

/// <summary>Lists the caller's usable contexts and reads one with its repositories the caller can read.</summary>
public sealed class SavedContextReadHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller)
    : IOperationHandler<ListSavedContextsRequest, ListSavedContextsResponse>, IOperationHandler<GetSavedContextRequest, GetSavedContextResponse>
{
    public async ValueTask<ListSavedContextsResponse> Handle(ListSavedContextsRequest request, CancellationToken cancellationToken)
    {
        var contexts = await SavedContextViews.Usable(db, caller.ActorId).AsNoTracking().ToListAsync(cancellationToken);
        return new() { Contexts = await SavedContextViews.SummariesAsync(db, authorization, [.. SavedContextViews.Ordered(contexts)], cancellationToken) };
    }

    public async ValueTask<GetSavedContextResponse> Handle(GetSavedContextRequest request, CancellationToken cancellationToken)
    {
        var context = await SavedContextViews.FindAsync(db, caller.ActorId, request.ContextId, cancellationToken);
        var summary = (await SavedContextViews.SummariesAsync(db, authorization, [context], cancellationToken))[0];
        var ids = await authorization.Repositories(RepositoryPermissions.MetadataRead)
            .Where(x => db.SavedContextRepositories.Any(m => m.ContextId == context.ContextId && m.RepositoryId == x.RepositoryId))
            .Select(x => x.RepositoryId).ToArrayAsync(cancellationToken);
        var repositories = await db.Repositories.AsNoTracking().Where(x => ids.Contains(x.RepositoryId))
            .Select(x => new { x.RepositoryId, x.Provider, x.ForgeOrigin, x.CurrentName }).ToListAsync(cancellationToken);
        var states = await RepositoryDirectoryStatus.ReadAsync(db, caller.TenantId, ids, cancellationToken);
        return new()
        {
            Context = summary,
            Repositories = [.. repositories.Where(x => states.ContainsKey(x.RepositoryId)).Select(x => new SavedContextRepositoryEntry
                {
                    RepositoryId = x.RepositoryId, Name = CodeRepositoryName.Canonical(x.ForgeOrigin, x.CurrentName), Provider = x.Provider.ToString(),
                    ForgeHost = new Uri(x.ForgeOrigin).IdnHost, Status = (RepositoryStatus)states[x.RepositoryId].Status
                })
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.RepositoryId)]
        };
    }
}
