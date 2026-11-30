using Corfedo.Contracts.Execution;
using Corfedo.Features.Integrations.Inbox;
using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Scheduling;

namespace Corfedo.Channel.Integrations.Tests.Runs;

/// <summary>Which failures of inbound processing are retried, and when processing gives up.</summary>
[Trait("Category", "Unit")]
public sealed class IntegrationInboundFailureTests
{
    [Fact]
    public void Unreachable_or_overloaded_services_are_retried_and_refusals_are_not()
    {
        Assert.All(new Exception[]
        {
            new SlackCallFailure(SlackCallFailure.Unreachable, "unreachable"), new SlackCallFailure(SlackCallFailure.RateLimited, "rate limited"),
            new SlackCallFailure("internal_error", "Slack failed"), new OperationFailure(FailureCode.Unavailable, "unavailable"),
            new OperationFailure(FailureCode.DeadlineExceeded, "deadline"), new TimeoutException()
        }, error => Assert.True(TransientFailures.Is(error), error.Message));
        Assert.All(new Exception[]
        {
            new SlackCallFailure("channel_not_found", "refused"), new OperationFailure(FailureCode.Conflict, "a run is in progress"),
            new OperationFailure(FailureCode.PermissionDenied, "denied"), new InvalidOperationException("defect")
        }, error => Assert.False(TransientFailures.Is(error), error.Message));
    }

    [Fact]
    public void Processing_gives_up_at_once_on_a_lasting_failure_and_after_the_last_retry_on_a_transient_one()
    {
        var transient = new SlackCallFailure("internal_error", "Slack failed.");
        Assert.All(Enumerable.Range(1, InboundProcessingSchedule.RetryDelays.Length), attempt => Assert.False(InboundProcessingSchedule.GivesUp(transient, attempt)));
        Assert.True(InboundProcessingSchedule.GivesUp(transient, InboundProcessingSchedule.RetryDelays.Length + 1));
        Assert.True(InboundProcessingSchedule.GivesUp(new SlackCallFailure("user_not_visible", "Slack refused."), 1));
        Assert.True(InboundProcessingSchedule.GivesUp(new OperationFailure(FailureCode.Conflict, "Refused."), 1));
        Assert.False(InboundProcessingSchedule.GivesUp(new OperationFailure(FailureCode.Unavailable, "Unavailable."), 1));
    }

    [Fact]
    public void A_request_counts_as_abandoned_only_after_its_longest_processing()
    {
        // Five attempts at the execution timeout and the four retry delays, a minute before the request counts as abandoned.
        Assert.Equal(TimeSpan.FromSeconds(5 * 60 + 2 + 10 + 30 + 120), InboundProcessingSchedule.Longest);
        Assert.True(IntegrationInboundSchedule.Abandoned >= InboundProcessingSchedule.Longest + TimeSpan.FromMinutes(1));
    }
}
