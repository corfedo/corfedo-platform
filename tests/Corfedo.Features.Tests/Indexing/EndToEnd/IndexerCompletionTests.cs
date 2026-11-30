namespace Corfedo.Features.Tests.Indexing.EndToEnd;

[Trait("Category", "EndToEnd")]
public sealed class IndexerCompletionTests
{
    [Fact(Explicit = true)]
    public Task A_queued_receipt_survives_lease_expiry_without_holding_database_connections() =>
        IndexerCompletionScenario.RunAsync("queue-expiry", TestContext.Current.CancellationToken);

    [Fact(Explicit = true)]
    public Task Transient_storage_failure_preserves_the_receipt_and_accepts_after_restoration() =>
        IndexerCompletionScenario.RunAsync("storage-retry", TestContext.Current.CancellationToken);

    [Fact(Explicit = true)]
    public Task Response_failure_before_receipt_commit_replays_the_original_report() =>
        IndexerCompletionScenario.RunAsync("rpc-before-commit", TestContext.Current.CancellationToken);

    [Fact(Explicit = true)]
    public Task Response_loss_after_receipt_commit_replays_without_duplicate_acceptance() =>
        IndexerCompletionScenario.RunAsync("rpc-after-commit", TestContext.Current.CancellationToken);

    [Fact(Explicit = true)]
    public Task Control_accepts_the_durable_receipt_after_worker_kill_and_runtime_removal() =>
        IndexerCompletionScenario.RunAsync("worker-removed", TestContext.Current.CancellationToken);
}
