using App = Corfedo.Contracts.Search;

namespace Corfedo.Channel.Web.Tests.WebApi;

// The browser channel is the only channel that returns search diagnostics.
[Trait("Category", "Unit")]
public sealed class BrowserSearchDiagnosticsTests
{
    private static readonly App.SearchDiagnostics Diagnostics = new()
    {
        Phases = new() { PrepareUs = 300, ExecuteUs = 1_110_000, CompleteUs = 200, TotalUs = 1_110_500 },
        Groups = [new() { Index = 0, Repositories = 2, Attempts = [new() { NodeId = "node-x", Outcome = App.SearchAttemptOutcome.Ok, LeaseUs = 5,
                GatewayQueueUs = 10, CallUs = 1_110_000, EngineQueueUs = 40, EngineComputeUs = 1_100_000 }] },
            new() { Index = 1, Repositories = 1, Attempts = [
                new() { NodeId = "node-y", Outcome = App.SearchAttemptOutcome.Unavailable, LeaseUs = 7, GatewayQueueUs = 0, CallUs = 900 },
                new() { NodeId = "node-a", Outcome = App.SearchAttemptOutcome.Ok, LeaseUs = 3, GatewayQueueUs = 1, CallUs = 20_000, EngineQueueUs = 2, EngineComputeUs = 19_000 }] }]
    };

    [Fact]
    public void Code_pages_map_phases_groups_and_attempts()
    {
        var page = BrowserSearchMapping.Page(new App.CodeSearchPage { Status = App.CodeSearchStatus.Complete,
            Execution = new() { WorkUnits = 1, ArtifactsExamined = 1, RetainedResults = 1 }, Diagnostics = Diagnostics });
        var diagnostics = page.Diagnostics!;
        Assert.Equal((300L, 1_110_000L, 200L, 1_110_500L), (diagnostics.Phases.PrepareUs, diagnostics.Phases.ExecuteUs, diagnostics.Phases.CompleteUs, diagnostics.Phases.TotalUs));
        Assert.Equal([0, 1], diagnostics.Groups.Select(x => x.Index));
        var failover = diagnostics.Groups[1].Attempts;
        Assert.Equal(["node-y", "node-a"], failover.Select(x => x.NodeId));
        Assert.Equal([BrowserSearchAttemptOutcome.Unavailable, BrowserSearchAttemptOutcome.Ok], failover.Select(x => x.Outcome));
        Assert.Null(failover[0].EngineComputeUs); Assert.Equal(19_000, failover[1].EngineComputeUs); Assert.Equal(3, failover[1].LeaseUs);
    }

    [Fact]
    public void Pages_without_diagnostics_map_none()
    {
        var page = BrowserSearchMapping.Page(new App.CodeSearchPage { Status = App.CodeSearchStatus.Complete,
            Execution = new() { WorkUnits = 1, ArtifactsExamined = 1, RetainedResults = 1 } });
        Assert.Null(page.Diagnostics);
    }

    // A search whose groups all failed has no engine summary but still reports its attempts.
    [Fact]
    public void Failed_pages_carry_diagnostics_without_an_execution_summary()
    {
        var page = BrowserSearchMapping.Page(new App.CodeSearchPage { Status = App.CodeSearchStatus.Unavailable, Diagnostics = Diagnostics });
        Assert.Null(page.Execution); Assert.Equal(2, page.Diagnostics!.Groups.Count);
    }
}
