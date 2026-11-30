using Corfedo.Ai.Prompts;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Runs;

/// <summary>
/// Resolves a run's repositories once at start: null for every repository of the starting selection, or the selected repositories and
/// the repositories of the actor's personal and the workspace saved contexts, intersected with what the starting invocation can read. Selected repositories must be
/// readable.
/// </summary>
public sealed class RunSources(CorfedoDbContext db, IApplicationAccess access)
{
    public async Task<IReadOnlyList<(long Id, string Name)>?> ResolveAsync(Guid actor, AiSourceRestriction sources, CancellationToken cancellationToken)
    {
        if (sources.Mode == AiSourceMode.All)
            return access.DelegatesAllRepositories(RepositoryPermissions.CodeRead) ? null : await ReadableAsync(null, cancellationToken);
        var contextIds = sources.SavedContextIds.ToArray();
        if (await db.SavedRepositoryContexts.CountAsync(x => (x.ActorId == actor || x.ActorId == null) && contextIds.Contains(x.ContextId), cancellationToken) != contextIds.Length)
            throw new OperationFailure(FailureCode.NotFound, "A selected saved context does not exist.");
        var fromContexts = await db.SavedContextRepositories.AsNoTracking().Where(x => contextIds.Contains(x.ContextId)).Select(x => x.RepositoryId)
            .ToArrayAsync(cancellationToken);
        var selection = await ReadableAsync([.. sources.RepositoryIds.Concat(fromContexts).Distinct()], cancellationToken);
        if (sources.RepositoryIds.Any(id => !selection.Any(x => x.Id == id)))
            throw new OperationFailure(FailureCode.NotFound, "A selected repository does not exist or is not readable.");
        if (selection.Count == 0) throw new OperationFailure(FailureCode.InvalidArgument, "The selected sources contain no readable repository.");
        return selection.Count <= ResourceKindSelection.MaximumResources ? selection
            : throw new OperationFailure(FailureCode.InvalidArgument, $"A run reads at most {ResourceKindSelection.MaximumResources} repositories.");
    }

    // Repositories the starting invocation can read code of, within its selection, by canonical name.
    private async Task<IReadOnlyList<(long Id, string Name)>> ReadableAsync(long[]? ids, CancellationToken cancellationToken)
    {
        long[] readable = await access.Repositories(RepositoryPermissions.CodeRead).Where(x => ids == null || ids.Contains(x.RepositoryId))
            .OrderBy(x => x.RepositoryId).Select(x => x.RepositoryId).ToArrayAsync(cancellationToken);
        var names = await CanonicalNames.ReadAsync(db, readable, cancellationToken);
        return [.. readable.Where(names.ContainsKey).Select(id => (id, names[id]))];
    }
}
