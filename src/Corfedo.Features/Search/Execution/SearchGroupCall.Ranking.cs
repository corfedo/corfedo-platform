using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Search.Execution;

// The calls of one group in the module ranking rounds. Each is one complete answer: a step without progress, an answer without an
// execution summary, with more work than allocated or with a partial reason, a statistics part a node would reject in a RankModules
// request and a candidate list that is not valid for the group are failures. A complete answer returns the work it did not spend and
// ends its replica lease when it is validated, so that a round's lease never holds the node from the next round; the lease ends
// neutral, since no authority confirmation follows the answer.
public sealed partial class SearchGroupCall
{
    // ModuleStatistics of a group in the rounds: the node's statistics part, to forward unchanged to RankModules. ModuleRankingCut.Part
    // applies the engine's acceptance rules for one part of the group; the gateway reads no score from it.
    public async Task<RankingRoundResult<ModuleStatisticsPart>> StatisticsAsync(SearchGroupWork work, PreparedCodeRead snapshot,
        ReadBudget budget, ReadAdmission.RequestLease admission, ReadBudget.WorkAllocation allocation) =>
        Settle(work, await CallAsync<ModuleStatisticsPart>(work, snapshot, budget, admission, allocation,
            async (node, limit, deadline, dispatched, cancellationToken) =>
            {
                var response = await engine.ExecuteAsync(node, work.Ranking.Statistics(limit), deadline, dispatched, cancellationToken);
                return response.ResultCase switch
                {
                    ModuleStatisticsResponse.ResultOneofCase.Statistics =>
                        Complete(ModuleRankingCut.Part(response.Statistics.Statistics, work.Group), response.Statistics.Execution),
                    ModuleStatisticsResponse.ResultOneofCase.MissingBuilds => new() { MissingBuilds = true },
                    ModuleStatisticsResponse.ResultOneofCase.InvalidQuery => new() { InvalidQuery = response.InvalidQuery },
                    ModuleStatisticsResponse.ResultOneofCase.NoProgress => new() { NoProgress = response.NoProgress },
                    _ => new()
                };
            }));

    // RankModules of a group in the rounds with every group's statistics part, the parts the pass measured: the node's candidate list,
    // validated for the group, to merge and cut with ModuleRankingCut. The primary attempt goes to the preferred node, the node that last
    // answered the group in the rounds, while the current read qualifies it for the group and the selector leases it; otherwise it, and
    // always the failover, selects among the eligible replicas.
    public async Task<RankingRoundResult<ModuleCandidateList>> RankAsync(SearchGroupWork work, PreparedCodeRead snapshot,
        ReadBudget budget, ReadAdmission.RequestLease admission, ReadBudget.WorkAllocation allocation, MeasuredStatisticsParts parts,
        EngineReadNode preferred) =>
        Settle(work, await CallAsync<ModuleCandidateList>(work, snapshot, budget, admission, allocation,
            async (node, limit, deadline, dispatched, cancellationToken) =>
            {
                var response = await engine.ExecuteAsync(node, work.Ranking.Rank(limit, parts), deadline, dispatched, cancellationToken);
                return response.ResultCase switch
                {
                    RankModulesResponse.ResultOneofCase.Candidates =>
                        Complete(ModuleRankingCut.Candidates(response.Candidates, work.Group), response.Candidates.Execution),
                    RankModulesResponse.ResultOneofCase.MissingBuilds => new() { MissingBuilds = true },
                    RankModulesResponse.ResultOneofCase.InvalidQuery => new() { InvalidQuery = response.InvalidQuery },
                    RankModulesResponse.ResultOneofCase.NoProgress => new() { NoProgress = response.NoProgress },
                    _ => new()
                };
            }, preferred));

    // An answer with a partial reason is not complete and carries no value.
    private static EngineAnswer<T> Complete<T>(T? answer, ExecutionSummary? execution) where T : class =>
        new() { Answer = execution is { PartialReasons.Count: 0 } ? answer : null, Execution = execution };

    private static RankingRoundResult<T> Settle<T>(SearchGroupWork work, GroupAttempt<T> call) where T : class
    {
        EngineReadNode? node = null;
        ulong spent = 0;
        if (call.Answer is not null)
        {
            spent = call.Execution!.WorkUnits;
            call.TakeWork().Account(spent);
            var route = call.TakeRoute();
            route.Dispose();
            node = route.Node;
        }
        return new(work.Group, call.Answer, call.Failure)
        {
            PartialReasons = call.PartialReasons, InvalidQuery = call.InvalidQuery, RequestRejected = call.RequestRejected, Attempts = call.Attempts,
            RefreshedAuthority = call.RefreshedAuthority, Node = node, WorkUnits = spent
        };
    }
}

/// <summary>
/// One group's answer in a module ranking round, or why it has none. It holds no work and no replica lease: both are settled when the
/// answer is validated.
/// </summary>
public sealed class RankingRoundResult<T> where T : class
{
    public SearchExecutionGroup Group { get; }
    // The validated answer; null when the call failed.
    public T? Answer { get; }
    public SearchCallFailure Failure { get; }
    // The engine's partial reasons of a group that answered without progress.
    internal IReadOnlyList<PartialReason> PartialReasons { get; init; } = [];
    // Why the engine does not run the query, which ends the whole operation; null for every other answer.
    internal QueryError? InvalidQuery { get; init; }
    // The request of the call's last attempt reached its node and the node rejected it as invalid (INVALID_ARGUMENT), as a node rejects
    // a RankModules request whose ranking inputs it does not agree with. False for every other failure, an INVALID_ARGUMENT raised before
    // the request was dispatched and an answer the gateway rejects included; such a call fails as Rejected all the same.
    internal bool RequestRejected { get; init; }
    // Every engine attempt of the call, in order, when the group's work asks for diagnostics.
    internal IReadOnlyList<SearchAttemptDiagnostics> Attempts { get; init; } = [];
    // The read a failover confirmed; the caller observes it as for a search call.
    public PreparedCodeRead? RefreshedAuthority { get; init; }
    // The node that gave the validated answer; null when the call failed.
    internal EngineReadNode? Node { get; init; }
    // The work of the validated answer, which the page's work total includes; zero when the call failed.
    internal ulong WorkUnits { get; init; }

    internal RankingRoundResult(SearchExecutionGroup group, T? answer, SearchCallFailure failure)
    {
        Group = group;
        Answer = answer;
        Failure = failure;
    }
}
