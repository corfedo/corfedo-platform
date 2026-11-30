using Corfedo.Contracts.Search;
using Corfedo.Runtime.Execution;

namespace Corfedo.Features.Search.History;

/// <summary>Captures current operation attribution before handing an event to the shared bounded publisher and the process's queue.</summary>
public sealed class GatewayReadEvents(GatewayReadCompletedPublisher publisher, InvocationContext invocation, GatewayReadCompletedQueue queue)
{
    public void Publish(GatewayReadCompletedKind kind, SearchHistoryInput? input,
        bool firstPage, bool preview, SearchHistoryRecording history, GatewayReadCompletedOutcome outcome, long resultCount, TimeSpan duration,
        bool resultCountLowerBound = false, int repositoriesSearched = 0, GatewaySearchScopeFeatures scopeFeatures = GatewaySearchScopeFeatures.None, long? repositoryId = null) =>
        publisher.Publish(queue, kind, invocation.Authority, input, firstPage, preview, history, outcome, resultCount, duration,
            resultCountLowerBound, repositoriesSearched, scopeFeatures, repositoryId);
}
