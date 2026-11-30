namespace Corfedo.Features.Tests.Indexing.EndToEnd;

[Trait("Category", "EndToEnd")]
public sealed class IndexerCapacityTests
{
    [Fact(Explicit = true)]
    public Task Competing_workers_preserve_receipt_capacity_across_restart_and_accept_both_builds() =>
        IndexerCapacityScenario.RunAsync(TestContext.Current.CancellationToken);
}
