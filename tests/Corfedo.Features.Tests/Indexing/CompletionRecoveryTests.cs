using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Testing.Hosting.Events;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Audit;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Completion;
using Corfedo.Features.Indexing.Revocation;

namespace Corfedo.Features.Tests.Indexing;

[Trait("Category", "Integration")]
public sealed class CompletionRecoveryTests
{
    // Hold validation beyond the original lease. The holder's renewals keep it; a database cut instead stops the queued validation, keeps the
    // receipt and capacity, and a takeover after natural expiry recovers it.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Recovery_renews_during_queued_storage_and_cancels_on_database_loss(bool disconnect)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var observer = new ProductConnectionProbe(forge.RuntimeConnectionString, forge.Identity.Database.ConnectionString);
        await using var network = new PostgresTcpFault(observer.ConnectionString);
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity,
            configure: forge.ConfigureControl, files: forge.ControlFiles, configuration: ShortValidationLease.Values,
            observed: network.ConnectionString, time: TimeProvider.System, recovery: true);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        // The process's own storage, through which its validation handler reads artifacts.
        using var gate = await ValidationSlotGate.HoldAsync(control.Services.GetRequiredService<Corfedo.Features.Indexing.Artifacts.EngineArtifactStorage>());
        try
        {
            Assert.Equal(CompletionDecision.Received, (await Report(control, input)).Decision);
            await gate.WaitForQueuedValidationAsync();
            var original = await ValidationClaims.ReadAsync(control, TestContext.Current.CancellationToken);
            Assert.NotNull(original.ExpiresAt);
            await Eventual.UntilAsync(async () => await observer.OpenConnectionsAsync() == 0,
                "server observation of released product sessions", TimeSpan.FromSeconds(1));
            var expiry = original.ExpiresAt!.Value;
            if (disconnect)
            {
                network.Cut();
                // Renewal may already have extended the lease before the cut; the stored expiry is the one that must lapse. Control's Corfedo
                // Work store connects through the cut, so this reads the column.
                await using var db = forge.Identity.TenantDb();
                await Eventual.UntilAsync(async () => await db.Database.SqlQuery<bool>(
                        $"SELECT \"ValidationLeaseExpiresAt\" <= clock_timestamp() AS \"Value\" FROM indexing.build_attempts").SingleAsync(),
                    "the validation lease lapses while the database is cut", TimeSpan.FromSeconds(35));
                var attempt = await db.IndexBuildAttempts.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
                Assert.Equal(IndexAttemptState.Completing, attempt.State);
                Assert.Equal(0, attempt.ValidationFailureCount); Assert.True(attempt.CompletionCapacityHeld);
                Assert.Empty(await db.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
                network.Restore();
            }
            else
            {
                await Eventual.UntilAsync(async () => (await ValidationClaims.ReadAsync(control)).ReadAt >= expiry,
                    "the original validation lease expires by PostgreSQL time", TimeSpan.FromSeconds(35));
                var renewed = await ValidationClaims.ReadAsync(control, TestContext.Current.CancellationToken);
                Assert.True(renewed.ExpiresAt > expiry); Assert.Equal(original.Epoch, renewed.Epoch);
                Assert.Empty(await ValidationClaims.ClaimAsync(control, cancellationToken: TestContext.Current.CancellationToken));
            }
            gate.Release();
            await Eventual.UntilAsync(async () => {
                await using var db = forge.Identity.TenantDb();
                return (await db.IndexBuildAttempts.AsNoTracking().SingleAsync()).State == IndexAttemptState.Accepted;
            }, "validation accepts the completion", TimeSpan.FromSeconds(30));
            Assert.Equal(CompletionDecision.AlreadyAccepted, (await Report(control, input)).Decision);
            await using (var db = forge.Identity.TenantDb())
            {
                Assert.Equal(0, (await db.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outstanding);
                var ended = await ValidationClaims.ReadAsync(control, TestContext.Current.CancellationToken);
                Assert.Null(ended.ExpiresAt); Assert.Null(ended.DueAt);
                if (disconnect) Assert.True(ended.Epoch > original.Epoch); else Assert.Equal(original.Epoch, ended.Epoch);
            }
        }
        finally { network.Restore(); gate.Release(); }
    }

    // Exit on either side of receipt SQL save, before commit. No handover may survive; the original worker must still renew and report successfully.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Process_exit_before_receipt_commit_preserves_worker_authority_without_inventing_handover(bool afterSave)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        var child = await TestProcess.RunAsync("dotnet", [typeof(CompletionRecoveryTests).Assembly.Location,
                afterSave ? "crash-before-receipt-commit" : "crash-before-receipt-save"],
            new Dictionary<string, string> { ["CORFEDO_CRASH_TEST_POSTGRES"] = await forge.Identity.Database.CreateRuntimeConnectionAsync() },
            JsonSerializer.Serialize(new CrashBuildInput { Completion = Convert.ToBase64String(input.ToByteArray()), Storage = control.Artifacts.Settings }), TimeSpan.FromSeconds(30));
        Assert.True(child.ExitCode == (afterSave ? 77 : 76), child.Output);
        await using (var db = forge.Identity.TenantDb())
        {
            var attempt = await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(IndexAttemptState.Running, attempt.State); Assert.Null(attempt.CompletionId); Assert.Null(attempt.CompletionPayload);
            Assert.Equal(1, (await db.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outstanding); Assert.Empty(await db.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Empty(await db.AuditEvents.Where(x => x.Action == "indexing.completion.received").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        Assert.Equal(LeaseDecision.Accepted, (await client.RenewBuildLeaseAsync(new() { Authority = input.Authority }, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        Assert.Equal(CompletionDecision.Received, (await Report(control, input)).Decision);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken); Assert.Equal(CompletionDecision.AlreadyAccepted, (await Report(control, input)).Decision);
    }

    private static Task<EngineControlFixture> Control(ForgeTestFixture forge) => EngineControlFixture.CreateAsync(TestOperations.Operations,
        identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, runtime: forge.ControlRuntime, observed: forge.ControlObserved);
    private static Task<CompleteBuildResponse> Report(EngineControlFixture control, CompleteBuildRequest input) =>
        new BuildCoordinator.BuildCoordinatorClient(control.Channel).CompleteBuildAsync(input, control.Headers()).ResponseAsync;

    [Fact]
    public async Task Receipt_commit_process_exit_recovers_autonomously_without_worker_replay()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var first = await Control(forge);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, first);
        var child = await TestProcess.RunAsync("dotnet", [typeof(CompletionRecoveryTests).Assembly.Location, "crash-after-receipt-commit"],
            new Dictionary<string, string> { ["CORFEDO_CRASH_TEST_POSTGRES"] = await forge.Identity.Database.CreateRuntimeConnectionAsync() },
            JsonSerializer.Serialize(new CrashBuildInput { Completion = Convert.ToBase64String(input.ToByteArray()), Storage = first.Artifacts.Settings }), TimeSpan.FromSeconds(45));
        Assert.True(child.ExitCode == 73, $"Expected receipt-commit exit, got {child.ExitCode}: {child.Output}");
        await using (var check = forge.Identity.TenantDb())
        {
            Assert.Equal(IndexAttemptState.Completing, (await check.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
            Assert.Empty(await check.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        await BuildLeaseRecords.ExpireLeasesAsync(first, TestContext.Current.CancellationToken);
        await first.StopAsync();
        // A separate host runs the production consumers; no CompleteBuild invocation wakes them.
        await using var second = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, runtime: forge.ControlRuntime, observed: forge.ControlObserved,
            artifactRoot: first.Artifacts.Root, configure: forge.ConfigureControl, files: forge.ControlFiles, recovery: true);
        await Eventual.UntilAsync(async () =>
        {
            await using var check = forge.Identity.TenantDb();
            return (await check.IndexBuildAttempts.SingleAsync()).State == IndexAttemptState.Accepted;
        }, "autonomous durable receipt recovery", TimeSpan.FromSeconds(15));
        await using var accepted = forge.Identity.TenantDb();
        Assert.Equal(5, await accepted.IndexArtifacts.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, (await accepted.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outstanding);
        Assert.Single(await accepted.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Missing_retry_backoff_is_bounded_and_unavailable_root_resets_consecutive_missing_evidence()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        File.Delete(control.Artifacts.Source(input.Manifest));
        Assert.Equal(CompletionDecision.Received, (await Report(control, input)).Decision);
        await using var db = forge.Identity.TenantDb();
        foreach (var seconds in new[] { 5, 10, 20, 40, 60, 60 })
        {
            await ValidationClaims.DueAsync(control, TestContext.Current.CancellationToken);
            await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
            var attempt = await db.IndexBuildAttempts.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(IndexAttemptState.Completing, attempt.State);
            var due = (await ValidationClaims.ReadAsync(control, TestContext.Current.CancellationToken)).DueAt;
            Assert.InRange((due - attempt.ValidationLastFailedAt)!.Value, TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(seconds + 1));
            Assert.Equal(input.Manifest.Sha256.ToByteArray(), attempt.ValidationMissingArtifactHash);
        }
        var marker = Path.Combine(control.Artifacts.Root, ".corfedo-root-id");
        var identity = await File.ReadAllTextAsync(marker, TestContext.Current.CancellationToken); File.Delete(marker);
        await ValidationClaims.DueAsync(control, TestContext.Current.CancellationToken);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        var unavailable = await db.IndexBuildAttempts.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("STORAGE_UNAVAILABLE", unavailable.ValidationLastErrorCode);
        Assert.Null(unavailable.ValidationMissingSince); Assert.Equal(0, unavailable.ValidationMissingObservationCount);
        await File.WriteAllTextAsync(marker, identity, TestContext.Current.CancellationToken);
        await ValidationClaims.DueAsync(control, TestContext.Current.CancellationToken);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, (await db.IndexBuildAttempts.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ValidationMissingObservationCount);
        // Controlled elapsed-history fault: two more positive observations are still required.
        await db.Database.ExecuteSqlRawAsync("UPDATE indexing.build_attempts SET \"ValidationMissingSince\" = clock_timestamp() - interval '16 minutes'", cancellationToken: TestContext.Current.CancellationToken);
        await ValidationClaims.DueAsync(control, TestContext.Current.CancellationToken);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(IndexAttemptState.Completing, (await db.IndexBuildAttempts.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        await ValidationClaims.DueAsync(control, TestContext.Current.CancellationToken);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(CompletionDecision.Rejected, (await Report(control, input)).Decision);
        Assert.Equal(0, (await db.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outstanding);
        Assert.Empty(await db.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Canonical_deletion_or_supersession_revokes_receipt_and_releases_count_once(bool delete)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        Assert.Equal(CompletionDecision.Received, (await Report(control, input)).Decision);
        var claim = Assert.Single(await ValidationClaims.ClaimAsync(control, cancellationToken: TestContext.Current.CancellationToken));
        await using var db = forge.Identity.TenantDb(); var repository = await db.Repositories.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        var before = await db.CompletionCapacities.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        if (delete)
        {
            var deleted = await forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = repository.RepositoryId, ExpectedRevision = repository.Revision }, forge.Identity.Authority, TestContext.Current.CancellationToken);
            // The Indexing subscriber of the deletion event revokes the receipt only for the deleting revision.
            Assert.False(await control.Destination.InvokeSystemAsync(new RevokeDeletedRepositoryBuilds { TenantId = repository.TenantId, RepositoryId = repository.RepositoryId,
                FenceRevision = deleted.FenceRevision - 1 }, TestContext.Current.CancellationToken));
            Assert.NotEqual(IndexAttemptState.Revoked, (await db.IndexBuildAttempts.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).State);
            await RepositoryDeletionEvents.DeliverAsync(control.Destination, repository.TenantId, repository.RepositoryId, deleted.FenceRevision, TestContext.Current.CancellationToken);
        }
        else { forge.Commit = new('c', 40); await forge.Gateway(false).InvokeAsync(new RequestIndexBuildRequest { RepositoryId = repository.RepositoryId,
            ExpectedConfigurationRevision = 1, IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority, TestContext.Current.CancellationToken); }
        Assert.Equal(CompletionDecision.Revoked, (await Report(control, input)).Decision);
        // Revocation writes only the attempt's state; its holder's next guarded finalization ends the lease without scheduling another attempt.
        Assert.False(await control.Destination.InvokeSystemAsync(new FinalizeEngineCompletion { Claim = claim, Result = CompletionProcessingResult.Retry }, TestContext.Current.CancellationToken));
        var lease = await ValidationClaims.ReadAsync(control, TestContext.Current.CancellationToken);
        Assert.Null(lease.ExpiresAt); Assert.Null(lease.DueAt);
        var after = await db.CompletionCapacities.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, after.Outstanding); Assert.Equal(before.ChargeBytes, after.ChargeBytes);
        Assert.Empty(await db.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        var revoked = Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.completion.revoked").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        if (delete) Assert.Equal((AuditSourceKind.Worker, RevokeDeletedRepositoryBuildsHandler.Source), (revoked.Source, revoked.SourceName));
        else Assert.Equal((AuditSourceKind.Invocation, forge.Identity.Authority.ActorId), (revoked.Source, revoked.ActorId));
        var detail = JsonSerializer.Deserialize<CompletionRevokedDetail>(revoked.Detail!, JsonSerializerOptions.Web)!;
        Assert.Equal(delete ? CompletionRevocationCause.RepositoryDeleted : CompletionRevocationCause.Superseded, detail.Cause);
        Assert.Equal(await db.IndexBuilds.Where(x => x.BuildId == Guid.Parse(revoked.SubjectKey)).Select(x => x.PinnedCommit).SingleAsync(TestContext.Current.CancellationToken), detail.Commit);
        var reference = Assert.Single(await db.AuditEventReferences.Where(x => x.AuditEventId == revoked.AuditEventId && x.Role == AuditReferenceRole.Repository)
            .ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal((repository.RepositoryId.ToString(CultureInfo.InvariantCulture), repository.CurrentName), (reference.Key, reference.Label));
    }

    [Fact]
    public async Task Validation_revokes_a_receipt_whose_build_is_no_longer_current_as_superseded()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        Assert.Equal(CompletionDecision.Received, (await Report(control, input)).Decision);
        var claim = Assert.Single(await ValidationClaims.ClaimAsync(control, cancellationToken: TestContext.Current.CancellationToken));
        await using (var system = forge.Identity.SystemDb())
            await system.Database.ExecuteSqlRawAsync("UPDATE catalog.repositories SET \"DesiredGeneration\" = \"DesiredGeneration\" + 1", TestContext.Current.CancellationToken);
        Assert.True(await control.Destination.InvokeSystemAsync(new FinalizeEngineCompletion { Claim = claim, Result = CompletionProcessingResult.Accepted }, TestContext.Current.CancellationToken));
        await using var db = forge.Identity.TenantDb();
        var revoked = Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.completion.revoked").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal((AuditSourceKind.Worker, "completion-recovery"), (revoked.Source, revoked.SourceName));
        Assert.Equal(CompletionRevocationCause.Superseded, JsonSerializer.Deserialize<CompletionRevokedDetail>(revoked.Detail!, JsonSerializerOptions.Web)!.Cause);
    }

    [Fact]
    public async Task Locked_receipt_is_skipped_without_granting_a_queued_validation_claim()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        Assert.Equal(CompletionDecision.Received, (await Report(control, input)).Decision);
        await using var db = forge.Identity.TenantDb(); await using var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM indexing.build_attempts FOR UPDATE", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(await ValidationClaims.ClaimAsync(control, cancellationToken: TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        var claims = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => ValidationClaims.ClaimAsync(control, 1)));
        Assert.Single(claims.SelectMany(x => x));
    }
}
