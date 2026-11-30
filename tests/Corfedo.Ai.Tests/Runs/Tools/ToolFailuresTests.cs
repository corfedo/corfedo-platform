using Corfedo.Ai.Runs.Tools;
using Corfedo.Contracts.Execution;

namespace Corfedo.Ai.Tests.Runs.Tools;

[Trait("Category", "Unit")]
public sealed class ToolFailuresTests
{
    // A capacity failure keeps its message, which names the limit that refused; an unavailable service and missing access use fixed messages.
    [Fact]
    public void A_capacity_failure_names_its_limit_and_stays_retryable()
    {
        var refused = ToolFailures.Of(new OperationFailure(FailureCode.ResourceExhausted, "Too many of your reads are running at once; retry when some finish."));
        Assert.Equal(("resource_exhausted", "Too many of your reads are running at once; retry when some finish.", true), (refused.Code, refused.Message, refused.Retryable));
        var unavailable = ToolFailures.Of(new OperationFailure(FailureCode.Unavailable, "node demo-search is draining"));
        Assert.Equal(("unavailable", "The search service is unavailable.", true), (unavailable.Code, unavailable.Message, unavailable.Retryable));
        Assert.Equal("Nothing exists here that this run may read.", ToolFailures.Of(new OperationFailure(FailureCode.PermissionDenied, "secret")).Message);
    }
}
