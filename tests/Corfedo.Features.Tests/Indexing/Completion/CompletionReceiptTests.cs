using Corfedo.Features.Indexing.Recovery;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Work;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Completion;

namespace Corfedo.Features.Tests.Indexing.Completion;

[Trait("Category", "Integration")]
public sealed class CompletionReceiptTests
{
    private static Task<CompleteBuildResponse> Report(EngineControlFixture control, CompleteBuildRequest input) =>
        new BuildCoordinator.BuildCoordinatorClient(control.Channel).CompleteBuildAsync(input, control.Headers()).ResponseAsync;
    private static Task<EngineControlFixture> Control(ForgeTestFixture forge) => EngineControlFixture.CreateAsync(TestOperations.Operations,
        identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, connection: forge.ObservedConnectionString);
    private static Task Process(EngineControlFixture control, CompletionClaim claim) =>
        new CompletionValidationHandler(control.Destination, control.Artifacts.Storage).ProcessAsync(claim.Lease, claim.TenantId, default);

    [Fact]
    public async Task Receipt_keeps_one_reservation_and_recovers_without_worker_authority_or_replay()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        var (node, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        await using var db = forge.Identity.TenantDb();
        var before = await db.CompletionCapacities.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, before.Outstanding); Assert.Equal(256 * 1024 * 1024, before.ChargeBytes);
        Assert.Equal(CompletionDecision.Received, (await Report(control, input)).Decision);
        var attempt = await db.IndexBuildAttempts.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(IndexAttemptState.Completing, attempt.State); Assert.Null(attempt.CompletedAt);
        Assert.Equal(input.Manifest.ToByteArray(), attempt.CompletionPayload); Assert.NotNull(attempt.CompletionReceivedAt);
        Assert.Empty(await db.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await db.RepositoryPublications.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        var received = await db.CompletionCapacities.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(before.Outstanding, received.Outstanding); Assert.Equal(before.ChargeBytes, received.ChargeBytes);
       
        Assert.Equal(LeaseDecision.Fenced, (await new BuildCoordinator.BuildCoordinatorClient(control.Channel)
            .RenewBuildLeaseAsync(new() { Authority = input.Authority }, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        await control.RestartAsync();
        node.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid()); await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(IndexBuildState.Accepted, (await db.IndexBuilds.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal(5, await db.IndexArtifacts.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(CompletionDecision.AlreadyAccepted, (await Report(control, input)).Decision);
        var accepted = await db.CompletionCapacities.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, accepted.Outstanding);
        var bytes = await db.IndexArtifacts.SumAsync(x => x.SizeBytes, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(bytes, accepted.ChargeBytes);
        Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.completion.received").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Full_or_reduced_admission_and_storage_outage_do_not_refuse_reserved_receipts()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        var bytes = await File.ReadAllBytesAsync(control.Artifacts.Source(input.Manifest), TestContext.Current.CancellationToken); File.Delete(control.Artifacts.Source(input.Manifest));
        await using var db = forge.Identity.SystemDb();
        await db.Database.ExecuteSqlRawAsync("UPDATE indexing.completion_capacity SET \"MaximumOutstanding\" = 1, \"BudgetBytes\" = 1", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CompletionDecision.Received, (await Report(control, input)).Decision);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        var attempt = await db.IndexBuildAttempts.IgnoreQueryFilters().AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(IndexAttemptState.Completing, attempt.State); Assert.Equal(1, attempt.ValidationFailureCount);
        Assert.Equal(1, attempt.ValidationMissingObservationCount);
        var lease = await ValidationClaims.ReadAsync(control, TestContext.Current.CancellationToken);
        Assert.NotNull(lease.DueAt); Assert.Null(lease.ExpiresAt);
        Assert.Equal(1, (await db.CompletionCapacities.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outstanding);
        await File.WriteAllBytesAsync(control.Artifacts.Source(input.Manifest), bytes, TestContext.Current.CancellationToken);
        await ValidationClaims.DueAsync(control, TestContext.Current.CancellationToken);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(CompletionDecision.AlreadyAccepted, (await Report(control, input)).Decision);
        Assert.Equal(0, (await db.CompletionCapacities.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outstanding);
    }

    [Fact]
    public async Task Concurrent_receipts_replay_read_only_and_conflicts_cannot_replace_or_recharge()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Report(control, input)));
        Assert.All(responses, response => Assert.Equal(CompletionDecision.Received, response.Decision));
        var changed = input.Clone(); changed.Failure = new() { Kind = BuildFailureKind.Storage };
        Assert.Equal(CompletionDecision.Conflict, (await Report(control, changed)).Decision);
        changed.Authority.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid());
        Assert.Equal(CompletionDecision.Fenced, (await Report(control, changed)).Decision);
        await using var db = forge.Identity.TenantDb();
        Assert.Equal(1, (await db.CompletionCapacities.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outstanding);
        Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.completion.received").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(input.Manifest.ToByteArray(), (await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).CompletionPayload);
    }

    [Fact]
    public async Task Expired_validation_owner_cannot_renew_finalize_retry_or_release_new_owner_capacity()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        Assert.Equal(CompletionDecision.Received, (await Report(control, input)).Decision);
        var first = Assert.Single(await ValidationClaims.ClaimAsync(control, cancellationToken: TestContext.Current.CancellationToken));
        await using var db = forge.Identity.TenantDb();
        await ValidationClaims.ExpireAsync(control, TestContext.Current.CancellationToken);
        var second = Assert.Single(await ValidationClaims.ClaimAsync(control, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(first.Lease.Epoch + 1, second.Lease.Epoch);
        Assert.False((await control.Services.GetRequiredService<LeaseOperations>().RenewAsync(first.Lease, TestContext.Current.CancellationToken)).Valid);
        foreach (var result in new[] { CompletionProcessingResult.Retry, CompletionProcessingResult.Rejected })
            Assert.False(await control.Destination.InvokeSystemAsync(new FinalizeEngineCompletion { Claim = first, Result = result }, TestContext.Current.CancellationToken));
        Assert.Equal(1, (await db.CompletionCapacities.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outstanding);
        await Process(control, second);
        Assert.Equal(CompletionDecision.AlreadyAccepted, (await Report(control, input)).Decision);
        Assert.False(await control.Destination.InvokeSystemAsync(new FinalizeEngineCompletion { Claim = second, Result = CompletionProcessingResult.Rejected }, TestContext.Current.CancellationToken));
        Assert.Equal(0, (await db.CompletionCapacities.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outstanding);
    }

    [Fact]
    public async Task Worker_failure_uses_receipt_then_failure_recorded_without_artifacts_or_success_claim()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control); input.Failure = new() { Kind = BuildFailureKind.Storage };
        Assert.Equal(CompletionDecision.Received, (await Report(control, input)).Decision);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(CompletionDecision.FailureRecorded, (await Report(control, input)).Decision);
        await using var db = forge.Identity.TenantDb();
        Assert.Empty(await db.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(IndexAttemptState.Failed, (await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal(IndexBuildState.Pending, (await db.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal(0, (await db.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outstanding);
        Assert.Equal(256 * 1024 * 1024, (await db.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ChargeBytes);
    }
}
