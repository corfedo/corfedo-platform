using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.History;

namespace Corfedo.Features.Tests.Search.History;

public sealed class SearchHistoryRecordingTests
{
    // A partial first page is a search the user ran and saw results of, for example in a workspace with a repository that is not indexed yet.
    [Theory]
    [InlineData(GatewayReadCompletedOutcome.Success, true)]
    [InlineData(GatewayReadCompletedOutcome.Partial, true)]
    [InlineData(GatewayReadCompletedOutcome.Unavailable, false)]
    [InlineData(GatewayReadCompletedOutcome.Invalid, false)]
    [InlineData(GatewayReadCompletedOutcome.Cancelled, false)]
    [InlineData(GatewayReadCompletedOutcome.Failed, false)]
    public void A_submitted_first_page_is_recorded_when_it_is_complete_or_partial(GatewayReadCompletedOutcome outcome, bool recorded)
    {
        var read = Submitted(outcome);

        Assert.Equal(recorded, read.RecordsHistory);
        Assert.False((read with { FirstPage = false }).RecordsHistory);
        Assert.False((read with { History = SearchHistoryRecording.Disabled }).RecordsHistory);
        Assert.False((read with { Preview = true }).RecordsHistory);
    }

    // History records only a search admitted in a known access episode of its own member.
    [Fact]
    public void A_search_without_the_stamp_of_its_member_is_not_recorded()
    {
        var read = Submitted(GatewayReadCompletedOutcome.Success);

        Assert.True(read.RecordsHistory);
        Assert.False((read with { Access = null }).RecordsHistory);
        Assert.False((read with { Access = read.Access! with { ActorId = Guid.NewGuid() } }).RecordsHistory);
        Assert.False((read with { Access = read.Access! with { TenantId = Guid.NewGuid() } }).RecordsHistory);
    }

    private static GatewayReadCompleted Submitted(GatewayReadCompletedOutcome outcome)
    {
        var (tenant, actor) = (Guid.NewGuid(), Guid.NewGuid());
        return new()
        {
            Kind = GatewayReadCompletedKind.Search, ActorId = actor, TenantId = tenant,
            Access = new() { TenantId = tenant, ActorId = actor, MemberRevision = 1, SecurityRevision = 1 },
            Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser },
            Search = new() { Query = "needle" }, FirstPage = true, Preview = false, History = SearchHistoryRecording.ExplicitSubmission,
            Outcome = outcome, ResultCount = 1, Duration = TimeSpan.FromMilliseconds(1)
        };
    }
}
