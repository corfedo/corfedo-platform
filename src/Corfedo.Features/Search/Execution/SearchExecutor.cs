using System.Runtime.CompilerServices;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;
using Google.Protobuf;

namespace Corfedo.Features.Search.Execution;

/// <summary>
/// Executes every logical group in bounded waves, spending one request allowance and retaining only merge winners between waves. A search
/// whose plan runs the module ranking rounds (<see cref="SearchExecutionPlan.RunsRankingRounds"/>) runs them first
/// (<see cref="ModuleRankingRounds"/>); its search round then searches the groups of the ranking corpus, each with its own modules of the
/// cut, or without a supplied ranking: every group when the groups' statistics parts differ or a node rejects a rank request, and the
/// group left alone when only one remains in the ranking corpus. A Search request with a supplied ranking that would exceed the engine
/// message limit fails the operation before the first wave. Each planned group's state in the request is one
/// <see cref="SearchGroupExecution"/>.
/// </summary>
public sealed class SearchExecutor(SearchGroupCall call, ReadExecutionOptions limits)
{
    // The rounds write how they ended to rankingRounds, owned by the caller, so that the caller reads it also when the execution throws:
    // for a plan that runs them, Unfinished from the start of the execution, before any check, and then their outcome; for a plan that
    // does not run them it stays None. Without one the execution keeps its own.
    public async Task<SearchExecution> ExecuteAsync(SearchExecutionPlan plan, PreparedCodeRead snapshot, int maximumHitBytes,
        ReadBudget budget, ReadAdmission.RequestLease admission, ByteString? searchAfter = null,
        StrongBox<GatewayRankingRoundsOutcome>? rankingRounds = null)
    {
        rankingRounds ??= new();
        if (plan.RunsRankingRounds) rankingRounds.Value = GatewayRankingRoundsOutcome.Unfinished;
        limits.Validate();
        budget.Check();
        var merge = new SearchMerge(plan, maximumHitBytes, searchAfter);
        SearchGroupExecution[] groups = [.. plan.Work.Select((work, index) => new SearchGroupExecution(work, index))];
        var execution = new SearchExecution(snapshot, merge, groups, rankingRounds);
        try
        {
            if (plan.RunsRankingRounds)
                rankingRounds.Value = await new ModuleRankingRounds(call, limits, execution, merge, budget, admission).RankAsync(groups);
            foreach (var group in groups) if (group.Ranking is { } ranking) group.Work.Ranking.CheckSearch(searchAfter, ranking);
            SearchGroupExecution[] pending = plan.RunsRankingRounds ? [.. groups.Where(x => !x.Left)] : groups;
            for (var offset = 0; offset < pending.Length; offset += limits.ConcurrentGroups)
            {
                budget.Check();
                // Reserve every primary in the wave before dispatch so failover cannot take another primary's share.
                var share = budget.RemainingWorkUnits / (ulong)(pending.Length - offset);
                var wave = pending.Skip(offset).Take(limits.ConcurrentGroups).ToArray();
                if (share == 0)
                {
                    foreach (var group in wave) merge.Unavailable(group.Work.Group, SearchCallFailure.ResourceLimit);
                    continue;
                }

                var allocations = new List<ReadBudget.WorkAllocation>(wave.Length);
                try
                {
                    foreach (var _ in wave) allocations.Add(budget.Allocate(share));
                }
                catch
                {
                    foreach (var allocation in allocations) allocation.Account(0);
                    throw;
                }

                var tasks = wave.Select((group, index) => call.ExecuteAsync(group.Work, execution.ConfirmationInput,
                    budget, admission, allocations[index], searchAfter, group.Ranking)).ToArray();
                SearchGroupCallResult[] results;
                try
                {
                    results = await Task.WhenAll(tasks);
                }
                catch
                {
                    // WhenAll observes every task. Successful siblings still own selection/work leases and must be released on any wave failure.
                    foreach (var task in tasks) if (task.IsCompletedSuccessfully) task.Result.Dispose();
                    throw;
                }

                for (var index = 0; index < results.Length; index++)
                {
                    execution.Own(results[index]);
                    wave[index].Searched(results[index].Attempts);
                }

                // A query the engine does not run fails the operation like a parse error, with no page.
                if (results.FirstOrDefault(x => x.InvalidQuery is not null)?.InvalidQuery is { } reason) throw CodeQueryParser.NotRun(reason);
                foreach (var result in results)
                {
                    if (result.RefreshedAuthority is { } refreshed)
                    {
                        execution.Observe(refreshed);
                        result.RefreshedAuthority = null;
                    }
                    if (result.Page is not { } page)
                    {
                        merge.Unavailable(result.Group, result.Failure, result.PartialReasons);
                        continue;
                    }

                    merge.Add(result.Group, page);
                    result.AccountValidatedPage();
                }
            }

            budget.Check();
            return execution;
        }
        catch
        {
            execution.Dispose();
            throw;
        }
    }
}

/// <summary>Owns successful selection leases until the operation confirms authority; contains no complete engine pages after a wave.</summary>
public sealed class SearchExecution : IDisposable
{
    private readonly SearchMerge _merge;
    private readonly IReadOnlyList<SearchGroupExecution> _groups;
    private readonly List<SearchGroupCallResult> _calls = [];
    private readonly StrongBox<GatewayRankingRoundsOutcome> _rankingRounds;
    private bool _disposed;
    public PreparedCodeRead ConfirmationInput { get; private set; }
    // How the module ranking rounds ended; None when the search does not run them.
    public GatewayRankingRoundsOutcome RankingRoundsOutcome => _rankingRounds.Value;
    internal SearchExecution(PreparedCodeRead snapshot, SearchMerge merge, IReadOnlyList<SearchGroupExecution> groups,
        StrongBox<GatewayRankingRoundsOutcome> rankingRounds)
    {
        ConfirmationInput = snapshot;
        _merge = merge;
        _groups = groups;
        _rankingRounds = rankingRounds;
    }
    internal void Own(SearchGroupCallResult result) => _calls.Add(result);
    // Every planned group whose work asks for diagnostics, in plan order, its index its position in the plan, with its search attempts and
    // its attempts in each module ranking round and pass; a group that left the ranking corpus or got no work has no search attempt.
    internal IReadOnlyList<SearchGroupDiagnostics> Groups => [.. _groups.Where(x => x.Work.Diagnostics).Select(x => x.Diagnostics())];

    // Private progress may be prepared before confirmation, but neither payload delivery nor replica success is authorized here.
    internal MergedSearch CaptureProgress()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _merge.Finish(ConfirmationInput.Repositories.Select(x => x.RepositoryId).ToHashSet(), ConfirmationInput.ScopeReduced);
    }

    // Carried terminal groups performed no work on this page; revoked execution members never contribute to the delivered event count.
    internal int RepositoriesSearched()
    {
        var delivered = ConfirmationInput.Repositories.Select(x => x.RepositoryId).ToHashSet();
        return _calls.Where(x => x.Failure == SearchCallFailure.None).Sum(x => x.Group.Builds.Count(b => delivered.Contains(b.RepositoryId)));
    }

    internal void Observe(PreparedCodeRead current)
    {
        if (current.Authority.TenantId != ConfirmationInput.Authority.TenantId || current.Authority.ActorId != ConfirmationInput.Authority.ActorId
            || current.ContinuityId != ConfirmationInput.ContinuityId)
            throw new OperationFailure(FailureCode.PermissionDenied, "Search confirmation belongs to a different invocation.");
        // Parallel retry confirmations may observe different access revisions. Intersect every observed delivery set so a re-grant never
        // restores removed payload or names.
        var allowed = ConfirmationInput.Repositories.Select(x => x.RepositoryId).ToHashSet();
        var routes = current.Repositories.Where(x => allowed.Contains(x.RepositoryId)).ToArray();
        if (routes.Length == 0) throw new OperationFailure(FailureCode.PermissionDenied, "No repository in the original scope remains authorized.");
        var reduced = ConfirmationInput.ScopeReduced || current.ScopeReduced || routes.Length != allowed.Count;
        var selection = current.Selection;
        if (selection is not null && ConfirmationInput.Selection is { } prior)
        {
            var included = routes.Select(x => x.RepositoryId).ToHashSet();
            var excluded = prior.View.Excluded.Select(x => x.RepositoryId).ToHashSet();
            selection = selection with { View = selection.View with
            {
                Included = Array.AsReadOnly(selection.View.Included.Where(x => included.Contains(x.RepositoryId)).ToArray()),
                Excluded = Array.AsReadOnly(selection.View.Excluded.Where(x => excluded.Contains(x.RepositoryId)).ToArray())
            } };
        }
        ConfirmationInput = current with { Repositories = Array.AsReadOnly(routes), Selection = selection, ScopeReduced = reduced,
            ExpiresAt = current.ExpiresAt < ConfirmationInput.ExpiresAt ? current.ExpiresAt : ConfirmationInput.ExpiresAt };
    }

    // Invoke only after final authority confirmation; no engine payload is delivered before this boundary.
    public MergedSearch Finish(PreparedCodeRead confirmed)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Observe(confirmed);
        foreach (var call in _calls) call.ConfirmReplica(ConfirmationInput);
        return _merge.Finish(ConfirmationInput.Repositories.Select(x => x.RepositoryId).ToHashSet(), ConfirmationInput.ScopeReduced);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var call in _calls) call.Dispose();
        _calls.Clear();
    }
}
