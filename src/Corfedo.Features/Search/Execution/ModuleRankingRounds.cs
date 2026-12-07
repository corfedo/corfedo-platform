using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Search.Execution;

/// <summary>
/// The module ranking rounds of one search over several groups, before its search round. The statistics round sends ModuleStatistics to
/// every group. Only a ranking corpus of at least two groups is ranked: a group that remains alone in it searches without a supplied
/// ranking, so that its node ranks its own pinned builds as in a search planned over one group. When the parts of the groups that
/// answered differ in ranking revision, terms digest or term count, no node would accept them together: the rank round is skipped and
/// every group searches without a supplied ranking, so each node ranks its own pinned builds. When no part has a term the query has no
/// module text and every group searches with an empty ranking; otherwise the rank round sends RankModules with every part to every group
/// and cuts the merged candidate lists. The gateway does not sum the parts: each node sums those of its request. A group's rank call
/// goes first to the node that last answered the group: the node that answered its statistics, which computed the group's part, or the
/// node that answered its rank call in a discarded pass. A group without an answer in a round leaves the ranking corpus: it is not
/// searched and the merge reports it unavailable with its failure. A rank pass that loses a group is discarded, since that group's part
/// is in every other group's scores, and the rank round runs again over the remaining groups with their parts only while at least two
/// remain. A rank request that a node rejects as invalid is the one exception: the nodes do not agree on the ranking inputs, as when the
/// parts differ, or the sums of the parts overflow, so the rank round ends after that batch with no further pass and no cut, and every
/// group still in the ranking corpus searches without a supplied ranking, the group whose request was rejected included. A candidate
/// list the gateway finds invalid is not such a rejection: its group leaves the corpus. Every round and
/// pass spends the read's one deadline and work allowance, and the page's work total includes the work of every validated answer of the
/// rounds. A rank pass in which a group's RankModules request would exceed the engine message limit fails the operation before it
/// dispatches any call: every group carries every part, so no group can leave the corpus to make the others fit.
/// </summary>
internal sealed class ModuleRankingRounds(SearchGroupCall call, ReadExecutionOptions limits, SearchExecution execution, SearchMerge merge,
    ReadBudget budget, ReadAdmission.RequestLease admission)
{
    // Runs the rounds over the planned groups of a plan that runs them (SearchExecutionPlan.RunsRankingRounds). Each group that answers
    // the statistics round keeps its part and the node that last answered it; each group that stays in the ranking corpus gets its
    // supplied ranking, unless the parts differ, a node rejects a rank request or it stays alone; each group without an answer in a round
    // leaves the corpus, except a group whose rank request a node rejected. The parts are released when the rounds end, however they end.
    // Returns how the rounds ended; a statistics round in which no share funded a call leaves no group in the corpus.
    internal async Task<GatewayRankingRoundsOutcome> RankAsync(IReadOnlyList<SearchGroupExecution> groups)
    {
        try
        {
            var statistics = await RoundAsync(groups, ModuleRankingRound.Statistics, 1,
                (group, allocation) => call.StatisticsAsync(group.Work, execution.ConfirmationInput, budget, admission, allocation));
            var corpus = new List<SearchGroupExecution>(groups.Count);
            foreach (var (group, result) in statistics)
            {
                if (result.Answer is { } part)
                {
                    group.Answered(part, result.Node!);
                    corpus.Add(group);
                }
                else Leave(group, result);
            }
            if (corpus.Count < 2) return GatewayRankingRoundsOutcome.FewerThanTwoGroups;
            if (!ModuleRankingCut.Agree([.. corpus.Select(x => x.Answer!.Value.Part)])) return GatewayRankingRoundsOutcome.PartsDiffered;
            if (corpus.All(x => ModuleRankingCut.Terms(x.Answer!.Value.Part) == 0))
            {
                foreach (var group in corpus) group.Ranked(new());
                return GatewayRankingRoundsOutcome.Ranked;
            }

            for (var pass = 1; corpus.Count > 1; pass++)
            {
                if (await RankPassAsync(corpus, pass) is { } outcome) return outcome;
                // Groups the discarded pass did not reach stay with their parts for the next pass.
                corpus = [.. corpus.Where(x => !x.Left)];
            }
            return GatewayRankingRoundsOutcome.FewerThanTwoGroups;
        }
        finally
        {
            foreach (var group in groups) group.RoundsEnded();
        }
    }

    // One rank pass over the corpus with every group's part, in plan order. When every group answers, each gets its own modules of the
    // cut and the pass returns Ranked. When a node rejects a group's rank request as invalid, the nodes do not agree on the ranking
    // inputs, as when the parts differ: the pass returns RankRejected after that batch, the groups of the batch without an answer for
    // another reason leave, and every other group, the rejected one included, searches without a supplied ranking. Otherwise a pass that
    // loses a group returns null with that group left, and each group that answered takes its next rank call first on the node that
    // answered it.
    private async Task<GatewayRankingRoundsOutcome?> RankPassAsync(IReadOnlyList<SearchGroupExecution> corpus, int pass)
    {
        var parts = PreparedRankingRequest.Measure(corpus.Select(x => x.Answer!.Value.Part));
        foreach (var group in corpus) group.Work.Ranking.CheckRank(parts);
        var candidates = await RoundAsync(corpus, ModuleRankingRound.Rank, pass,
            (group, allocation) => call.RankAsync(group.Work, execution.ConfirmationInput, budget, admission, allocation, parts, group.Answer!.Value.Node),
            stopAtLoss: true);
        if (candidates.Count == corpus.Count && candidates.All(x => x.Result.Answer is not null))
        {
            var rankings = ModuleRankingCut.Cut([.. candidates.Select(x => x.Result.Answer!)]);
            for (var index = 0; index < candidates.Count; index++) candidates[index].Group.Ranked(rankings[index]);
            return GatewayRankingRoundsOutcome.Ranked;
        }
        var rejected = candidates.Any(x => x.Result.RequestRejected);
        foreach (var (group, result) in candidates)
        {
            if (result.Answer is not null) group.Answered(result.Node!);
            else if (!result.RequestRejected) Leave(group, result);
        }
        return rejected ? GatewayRankingRoundsOutcome.RankRejected : null;
    }

    // One round over the groups in batches of ConcurrentGroups, with each group's result, in their order. Each primary takes half the
    // share a search call takes of the remaining work: the other half stays for its failover, since a dispatched call that fails keeps
    // its debit. A complete answer returns what it did not spend, so a later batch or round shares what is left. A group whose share is
    // zero gets no call and fails with ResourceLimit. With stopAtLoss the round ends after a batch in which a group has no answer. The
    // work of every validated answer counts in the page's work total, whatever happens to the pass or the group later.
    private async Task<IReadOnlyList<(SearchGroupExecution Group, RankingRoundResult<T> Result)>> RoundAsync<T>(
        IReadOnlyList<SearchGroupExecution> groups, ModuleRankingRound round, int pass,
        Func<SearchGroupExecution, ReadBudget.WorkAllocation, Task<RankingRoundResult<T>>> send, bool stopAtLoss = false) where T : class
    {
        var results = new List<(SearchGroupExecution, RankingRoundResult<T>)>(groups.Count);
        for (var offset = 0; offset < groups.Count; offset += limits.ConcurrentGroups)
        {
            budget.Check();
            var share = budget.RemainingWorkUnits / (2 * (ulong)(groups.Count - offset));
            var batch = groups.Skip(offset).Take(limits.ConcurrentGroups).ToArray();
            RankingRoundResult<T>[] answers;
            if (share == 0) answers = [.. batch.Select(group => new RankingRoundResult<T>(group.Work.Group, null, SearchCallFailure.ResourceLimit))];
            else
            {
                var allocations = new List<ReadBudget.WorkAllocation>(batch.Length);
                try
                {
                    foreach (var _ in batch) allocations.Add(budget.Allocate(share));
                }
                catch
                {
                    foreach (var allocation in allocations) allocation.Account(0);
                    throw;
                }
                // A round result holds no work and no replica lease, so a failed batch leaves nothing to release.
                answers = await Task.WhenAll(batch.Select((group, index) => send(group, allocations[index])));
            }

            for (var index = 0; index < answers.Length; index++)
            {
                batch[index].Record(round, pass, answers[index].Attempts);
                merge.AddRoundWork(answers[index].WorkUnits);
                results.Add((batch[index], answers[index]));
            }
            // A query the engine does not run fails the operation like a parse error, with no page.
            if (answers.FirstOrDefault(x => x.InvalidQuery is not null)?.InvalidQuery is { } reason) throw CodeQueryParser.NotRun(reason);
            foreach (var answer in answers) if (answer.RefreshedAuthority is { } refreshed) execution.Observe(refreshed);
            if (stopAtLoss && answers.Any(x => x.Answer is null)) break;
        }
        return results;
    }

    // A group without an answer in a round is not searched in this request.
    private void Leave<T>(SearchGroupExecution group, RankingRoundResult<T> result) where T : class
    {
        merge.Unavailable(group.Work.Group, result.Failure, result.PartialReasons);
        group.Leave();
    }
}
