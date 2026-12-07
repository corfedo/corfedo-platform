using Corfedo.Contracts.Search;
using Corfedo.Features.Search.State;
using Corfedo.Runtime.Execution;

namespace Corfedo.Features.Search.History;

/// <summary>
/// Captures current operation attribution and the access episode that admitted the operation before handing an event to the shared
/// bounded publisher and the process's queue.
/// </summary>
public sealed class GatewayReadEvents(GatewayReadCompletedPublisher publisher, InvocationContext invocation, ReadAuthority authority,
    GatewayReadCompletedQueue queue)
{
    // Reads other than searches run no module ranking rounds and keep rankingRoundsOutcome None, which the publisher requires of them; the
    // search flow passes the last outcome its rounds wrote, also when the search failed.
    public void Publish(GatewayReadCompletedKind kind, SearchHistoryInput? input,
        bool firstPage, bool preview, SearchHistoryRecording history, GatewayReadCompletedOutcome outcome, long resultCount, TimeSpan duration,
        bool resultCountLowerBound = false, int repositoriesSearched = 0, GatewaySearchScopeFeatures scopeFeatures = GatewaySearchScopeFeatures.None, long? repositoryId = null,
        GatewayRankingRoundsOutcome rankingRoundsOutcome = GatewayRankingRoundsOutcome.None) =>
        publisher.Publish(queue, kind, invocation.Authority, authority.Admitted, input, firstPage, preview, history, outcome, resultCount, duration,
            rankingRoundsOutcome, resultCountLowerBound, repositoriesSearched, scopeFeatures, repositoryId);
}
