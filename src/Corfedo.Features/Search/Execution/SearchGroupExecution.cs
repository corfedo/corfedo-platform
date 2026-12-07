using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Engine;

namespace Corfedo.Features.Search.Execution;

/// <summary>
/// One planned group in one search request and everything the request learns about it across its calls. The executor creates one per
/// group of the plan, in plan order. The module ranking rounds record the group's statistics part with the node that last answered the
/// group while they run, its ranking of the cut and whether it left the ranking corpus; the search round sends the group's ranking.
/// When the work asks for diagnostics the group keeps its engine attempts in every round and pass and in its search.
/// </summary>
internal sealed class SearchGroupExecution(SearchGroupWork work, int index)
{
    private List<SearchRoundDiagnostics>? _rounds;
    private IReadOnlyList<SearchAttemptDiagnostics> _attempts = [];

    public SearchGroupWork Work { get; } = work;
    // The group's position in the plan.
    public int Index { get; } = index;
    // The group's answer in the rounds: its statistics part, forwarded to every group's RankModules, and the node that last answered the
    // group, which takes the group's next rank call first. Null until the group answers the statistics round, and again once it leaves
    // the ranking corpus or the rounds end.
    public (ModuleStatisticsPart Part, EngineReadNode Node)? Answer { get; private set; }
    // The supplied ranking of the group's search: its modules of the cut, or empty when the query has no module text. Null when the group
    // searches without one: the search does not run the rounds, the groups' statistics parts differ, a node rejected a rank request, or
    // the group is the only one left in the ranking corpus.
    public ModuleRanking? Ranking { get; private set; }
    // The group left the ranking corpus: a round gave it no answer, other than a node's rejection of its rank request, the merge reports
    // it unavailable and it is not searched.
    public bool Left { get; private set; }

    internal void Answered(ModuleStatisticsPart part, EngineReadNode node) => Answer = (part, node);

    // A rank call of the group answered on the node.
    internal void Answered(EngineReadNode node) => Answer = (Answer!.Value.Part, node);

    internal void Ranked(ModuleRanking ranking) => Ranking = ranking;

    // A group that left holds no part.
    internal void Leave()
    {
        Left = true;
        Answer = null;
    }

    // Releases the statistics part, which nothing reads after the rounds.
    internal void RoundsEnded() => Answer = null;

    // The group's attempts in one round and pass; empty for a group that got no work in it.
    internal void Record(ModuleRankingRound round, int pass, IReadOnlyList<SearchAttemptDiagnostics> attempts)
    {
        if (Work.Diagnostics) (_rounds ??= []).Add(new() { Round = round, Pass = pass, Attempts = attempts });
    }

    // The group's attempts in its search; a group that got no work in the search round has none.
    internal void Searched(IReadOnlyList<SearchAttemptDiagnostics> attempts)
    {
        if (Work.Diagnostics) _attempts = attempts;
    }

    // A group pins one build per repository.
    internal SearchGroupDiagnostics Diagnostics() => new()
    {
        Index = Index, Repositories = Work.Group.Builds.Count, Attempts = _attempts, Rounds = _rounds
    };
}
