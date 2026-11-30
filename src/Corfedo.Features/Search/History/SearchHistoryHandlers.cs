using Corfedo.Contracts.Authorization;
using System.Data;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Microsoft.EntityFrameworkCore;
using Corfedo.Work;
using Corfedo.Features.Search.Query;

namespace Corfedo.Features.Search.History;

// These caller operations manage private history. Only the internal activity consumer creates entries.
public sealed class SearchHistoryHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation, JobOperations jobs) :
    IOperationHandler<ListSearchHistoryRequest, ListSearchHistoryResponse>,
    IOperationHandler<RemoveSearchHistoryRequest, RemoveSearchHistoryResponse>, IOperationHandler<ClearSearchHistoryRequest, ClearSearchHistoryResponse>,
    IOperationHandler<SetSearchHistoryPreferenceRequest, SetSearchHistoryPreferenceResponse>
{
    public async ValueTask<ListSearchHistoryResponse> Handle(ListSearchHistoryRequest request, CancellationToken ct)
    {
        // Listing needs a coherent authorized read.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var preference = await db.SearchHistoryPreferences.AsNoTracking().Where(x => x.ActorId == invocation.ActorId)
            .Select(x => new { x.KeepSearchHistory, x.SearchHistoryClearedAt }).SingleOrDefaultAsync(ct);
        // Entries submitted up to the last opt-out stay hidden in every workspace until the purge job removes them.
        var clearedAt = preference?.SearchHistoryClearedAt;
        var rows = await db.SearchHistoryEntries.AsNoTracking().Where(x => clearedAt == null || x.LastSubmittedAt > clearedAt)
            .OrderByDescending(x => x.LastSubmittedAt).ThenByDescending(x => x.EntryId).Take(20).ToArrayAsync(ct);
        await transaction.CommitAsync(ct);
        return new() { KeepSearchHistory = preference?.KeepSearchHistory ?? true, Entries = Array.AsReadOnly(rows.Select(x => new SearchHistoryItem
        {
            EntryId = x.EntryId, Query = x.Query, CaseMode = (CodeCaseMode)x.CaseMode, ResultType = (CodeResultType)x.ResultType,
            Scope = FromStored(x.Scope), LastSubmittedAt = x.LastSubmittedAt
        }).ToArray()) };
    }

    public async ValueTask<RemoveSearchHistoryResponse> Handle(RemoveSearchHistoryRequest request, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await AdmitMutationAsync(ct);
        var removed = await db.SearchHistoryEntries.Where(x => x.EntryId == request.EntryId).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct); return new() { Removed = removed };
    }

    public async ValueTask<ClearSearchHistoryResponse> Handle(ClearSearchHistoryRequest request, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await AdmitMutationAsync(ct);
        var removed = await db.SearchHistoryEntries.ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct); return new() { Removed = removed };
    }

    public async ValueTask<SetSearchHistoryPreferenceResponse> Handle(SetSearchHistoryPreferenceRequest request, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await AdmitMutationAsync(ct);
        var actor = invocation.ActorId;
        // The preference is the actor's, in every workspace. Turning it off sets the watermark that hides the actor's entries submitted up
        // to now in every workspace, removes this workspace's entries here and requests the purge of the other workspaces'
        // (SearchHistoryPurge). The actor's row lock, taken before the clock is read, orders the change before any entry recorded later.
        // Turning it on keeps the watermark.
        var preference = await db.SearchHistoryPreferences.SingleOrDefaultAsync(x => x.ActorId == actor, ct);
        if (preference is null) db.SearchHistoryPreferences.Add(preference = new() { ActorId = actor });
        preference.KeepSearchHistory = request.KeepSearchHistory;
        if (!request.KeepSearchHistory)
        {
            var clearedAt = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
            preference.SearchHistoryClearedAt = clearedAt;
            await db.SaveChangesAsync(ct);
            await db.SearchHistoryEntries.ExecuteDeleteAsync(ct);
            await SearchHistoryPurge.RequestAsync(db, jobs, actor, clearedAt, ct);
        }
        else await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct); return new() { KeepSearchHistory = request.KeepSearchHistory };
    }

    // Locks the caller's actor row, which serializes the caller's history changes with recording, and requires the declared authorization.
    private async Task AdmitMutationAsync(CancellationToken ct)
    {
        var caller = invocation;
        var actors = db.Actors.FromSqlInterpolated($"SELECT * FROM identity.actors WHERE \"ActorId\" = {caller.ActorId} FOR UPDATE");
        var actor = await actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking().SingleOrDefaultAsync(ct);
        await authorization.RequireDeclaredAsync(ct);
        if (actor is null) throw new OperationFailure(FailureCode.PermissionDenied, "Current actor access is required.");
    }

    internal static SearchHistorySelection CanonicalScope(SearchHistoryInput request)
    {
        request.Validate();
        var scope = request.Scope ?? throw Invalid("History scope is required.");
        static long[]? Repositories(IReadOnlyList<long>? ids) => ids?.Distinct().Order().ToArray();
        var parsed = CodeQueryParser.Parse(request.Query, request.CaseMode, request.ResultType);
        if (parsed.ResultType is CodeResultType.File or CodeResultType.Path) CodeQueryMapping.Map(parsed.Query, scope.Directory);
        return new() { RepositoryIds = Repositories(scope.RepositoryIds), ContextIds = scope.ContextIds?.Distinct().Order().ToArray(),
            ExcludedRepositoryIds = Repositories(scope.ExcludedRepositoryIds)!, Directory = scope.Directory is null ? null : scope.Directory with { } };
    }
    internal static SearchHistoryScope ToStored(SearchHistorySelection scope) => new()
    {
        RepositoryIds = scope.RepositoryIds?.ToArray(), ContextIds = scope.ContextIds?.ToArray(), ExcludedRepositoryIds = scope.ExcludedRepositoryIds.ToArray(),
        DirectoryRepositoryId = scope.Directory?.RepositoryId, DirectoryPrefix = scope.Directory?.Prefix
    };
    private static SearchHistorySelection FromStored(SearchHistoryScope scope) => new()
    {
        RepositoryIds = scope.RepositoryIds is null ? null : Array.AsReadOnly(scope.RepositoryIds),
        ContextIds = scope.ContextIds is null ? null : Array.AsReadOnly(scope.ContextIds), ExcludedRepositoryIds = Array.AsReadOnly(scope.ExcludedRepositoryIds),
        Directory = scope.DirectoryRepositoryId is null ? null : new() { RepositoryId = scope.DirectoryRepositoryId.Value, Prefix = scope.DirectoryPrefix! }
    };
    private static OperationFailure Invalid(string message) => new(FailureCode.InvalidArgument, message);
}
