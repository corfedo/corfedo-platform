using static Corfedo.Testing.Hosting.Fleet.BuildAssignment;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Corfedo.Features.Engine;
using Corfedo.Testing.Audit;
using Corfedo.Features.Indexing.Completion;

namespace Corfedo.Features.Tests.Indexing.Completion;

// In the indexing admission collection: the retry test's single claims must pass the process-wide claim gate to assert their assignments.
[Collection("Indexing admission")]
[Trait("Category", "Integration")]
public sealed class BuildCompletionTests
{
    [Fact]
    public async Task Concurrent_different_valid_manifests_accept_only_one_outcome()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var (_, input) = await AssignAsync(forge, control); var other = input.Clone();
        other.CompletionId = EngineGuid.ToBytes(Guid.NewGuid());
        other.Manifest = control.Artifacts.Manifest(control.Artifacts.Shards().Concat(
            [control.Artifacts.Write(ArtifactKind.Dependencies)]), datasets: true);
        var results = await Task.WhenAll(CompleteAsync(control, input), CompleteAsync(control, other));
        Assert.Single(results, x => x.Decision == CompletionDecision.Received); Assert.Single(results, x => x.Decision == CompletionDecision.Conflict);
        var winner = results[0].Decision == CompletionDecision.Received ? input : other;
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        await using var db = forge.Identity.TenantDb(); var build = await db.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(winner.Manifest.Sha256.ToByteArray(), build.AcceptedManifestHash); Assert.Equal(control.Artifacts.CommittedAt, build.CommittedAt);
        Assert.Equal(5, await db.IndexArtifacts.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        await Eventual.UntilAsync(async () => await WorkCount(db) == 1, "single winning completion event job");
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Received_missing_output_retries_and_corruption_records_terminal_rejection(bool corrupt)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var (_, input) = await AssignAsync(forge, control); var path = control.Artifacts.Source(input.Manifest); var bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        if (corrupt) await File.WriteAllTextAsync(path, "corrupt", TestContext.Current.CancellationToken); else File.Delete(path);
        Assert.Equal(CompletionDecision.Received, (await CompleteAsync(control, input)).Decision);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        await using (var db = forge.Identity.TenantDb())
        {
            var attempt = await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(corrupt ? IndexAttemptState.Rejected : IndexAttemptState.Completing, attempt.State);
            Assert.NotNull(attempt.CompletionId); Assert.Empty(await db.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Equal(0, await WorkCount(db));
            Assert.Equal(0, await ProjectionRequests(db, TestContext.Current.CancellationToken));
        }
        if (!corrupt) await ValidationClaims.DueAsync(control, TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(path, bytes, TestContext.Current.CancellationToken); await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(corrupt ? CompletionDecision.Rejected : CompletionDecision.AlreadyAccepted, (await CompleteAsync(control, input)).Decision);
    }
    // A manifest from another output revision than the build targets, or from before revisions were recorded, is invalid output.
    [Theory]
    [InlineData(EngineCompatibility.OutputRevision + 1)] [InlineData(null)]
    public async Task A_manifest_at_another_output_revision_is_rejected(int? revision)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var (_, input) = await AssignAsync(forge, control);
        input.Manifest = control.Artifacts.Manifest(control.Artifacts.Shards(), mutate: body =>
        {
            if (revision is { } value) body["output_revision"] = value; else body.Remove("output_revision");
        });
        Assert.Equal(CompletionDecision.Received, (await CompleteAsync(control, input)).Decision);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        await using var db = forge.Identity.TenantDb();
        var attempt = await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(IndexAttemptState.Rejected, attempt.State);
        Assert.Empty(await db.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        var commit = (await db.IndexBuilds.SingleAsync(TestContext.Current.CancellationToken)).PinnedCommit;
        Assert.Equal($$"""{"attempt":1,"commit":"{{commit}}","errorCode":"INVALID_ARTIFACT"}""", AuditJson.Canonical((await db.AuditEvents
            .SingleAsync(x => x.Action == "indexing.completion.rejected", TestContext.Current.CancellationToken)).Detail));
    }
    [Fact]
    public async Task PostgreSQL_requires_a_failure_kind_for_a_recorded_failed_completion()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var (_, input) = await AssignAsync(forge, control);
        await using var db = forge.Identity.TenantDb(); var build = EngineGuid.FromBytes(input.Authority.Build.BuildId);
        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE indexing.build_attempts SET "State" = 2, "CompletionId" = {Guid.NewGuid()},
                "CompletionFingerprint" = {new byte[32]}, "CompletedAt" = {control.Clock.GetUtcNow()}, "FailureKind" = NULL
            WHERE "TenantId" = {forge.Identity.Tenant} AND "BuildId" = {build} AND "AttemptNumber" = 1
            """, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }
    [Fact]
    public async Task Process_exit_after_acceptance_commit_preserves_work_and_replays_without_source_files()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var (_, input) = await AssignAsync(forge, control);
        var childInput = System.Text.Json.JsonSerializer.Serialize(new CrashBuildInput
            { Completion = Convert.ToBase64String(input.ToByteArray()), Storage = control.Artifacts.Settings });
        var child = await TestProcess.RunAsync("dotnet", [typeof(BuildCompletionTests).Assembly.Location, "crash-after-build-commit"],
            new Dictionary<string, string> { ["CORFEDO_CRASH_TEST_POSTGRES"] = await forge.Identity.Database.CreateRuntimeConnectionAsync() }, childInput, TimeSpan.FromSeconds(45));
        Assert.True(child.ExitCode == 73, $"Expected post-commit exit; child returned {child.ExitCode}: {child.Output}");
        await using (var db = forge.Identity.TenantDb())
        {
            Assert.Equal(IndexBuildState.Accepted, (await db.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
            Assert.Equal(5, await db.IndexArtifacts.CountAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Single(await db.RepositoryPublications.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Single(await db.DependencyProjections.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            // The acceptance's commit holds the accepted-build event job of each subscription (fleet and intelligence).
            Assert.Equal((1, 1), (await WorkCount(db), await IntelligenceCount(db)));
        }
        Directory.Delete(control.Artifacts.Root, recursive: true);
        await control.RestartAsync();
        Assert.Equal(CompletionDecision.AlreadyAccepted, (await CompleteAsync(control, input)).Decision);
        // The replay publishes nothing again.
        await using var verify = forge.Identity.TenantDb();
        Assert.Equal((1, 1), (await WorkCount(verify), await IntelligenceCount(verify)));
    }
    private static Task<EngineControlFixture> ControlAsync(ForgeTestFixture forge, RollbackAfterSave? fault = null) => EngineControlFixture.CreateAsync(TestOperations.Operations,
        fault, forge.Identity, forge.ConfigureControl, forge.ControlRuntime, observed: forge.ControlObserved, files: forge.ControlFiles);
    private static Task<CompleteBuildResponse> CompleteAsync(EngineControlFixture control, CompleteBuildRequest input) =>
        new BuildCoordinator.BuildCoordinatorClient(control.Channel).CompleteBuildAsync(input, control.Headers()).ResponseAsync;

    [Fact]
    public async Task Acceptance_commits_all_state_and_replays_original_authority_after_restart_expiry_and_incarnation_change()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var (node, input) = await AssignAsync(forge, control);
        Assert.Equal(CompletionDecision.Received, (await CompleteAsync(control, input)).Decision);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        await using (var db = forge.Identity.TenantDb())
        {
            Assert.Equal(IndexBuildState.Accepted, (await db.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
            Assert.Equal(IndexAttemptState.Accepted, (await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
            Assert.Equal(5, await db.IndexArtifacts.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
            var build = EngineGuid.FromBytes(input.Authority.Build.BuildId);
            Assert.Equal(build, (await db.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).TargetBuildId);
            Assert.Null((await db.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ServingBuildId);
            Assert.Equal(build, (await db.DependencyProjections.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).DesiredBuildId);
            Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            await Eventual.UntilAsync(async () => await WorkCount(db) == 1, "accepted-build event job");
        }
        Directory.Delete(control.Artifacts.Root, recursive: true);
        await control.RestartAsync(); control.Clock.Advance(TimeSpan.FromHours(1));
        node.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid());
        await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(CompletionDecision.AlreadyAccepted, (await CompleteAsync(control, input)).Decision);
        var conflict = input.Clone(); conflict.CompletionId = EngineGuid.ToBytes(Guid.NewGuid());
        Assert.Equal(CompletionDecision.Conflict, (await CompleteAsync(control, conflict)).Decision);
        conflict = input.Clone(); conflict.Manifest.Sha256 = Google.Protobuf.ByteString.CopyFrom(new byte[32]);
        Assert.Equal(CompletionDecision.Conflict, (await CompleteAsync(control, conflict)).Decision);
        // Authority is the node's incarnation; the lease token is a fence the platform does not read.
        var forged = input.Clone(); forged.Authority.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid());
        Assert.Equal(CompletionDecision.Fenced, (await CompleteAsync(control, forged)).Decision);
        await using var verify = forge.Identity.TenantDb(); Assert.Equal(5, await verify.IndexArtifacts.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, await WorkCount(verify));
    }

    [Fact]
    public async Task Concurrent_identical_completions_create_one_receipt_and_one_acceptance()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var (_, input) = await AssignAsync(forge, control);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => CompleteAsync(control, input)));
        Assert.All(results, result => Assert.Equal(CompletionDecision.Received, result.Decision));
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        await using var db = forge.Identity.TenantDb(); Assert.Equal(5, await db.IndexArtifacts.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.completion.received").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        await Eventual.UntilAsync(async () => await WorkCount(db) == 1, "single accepted-build event job");
    }

    [Fact]
    public async Task Failure_after_saved_acceptance_rolls_back_entire_commit_family_and_retry_succeeds()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var fault = new RollbackAfterSave(async (db, ct) =>
        {
            Assert.Equal(IndexBuildState.Accepted, (await db.IndexBuilds.SingleAsync(ct)).State);
            Assert.Equal(5, await db.IndexArtifacts.CountAsync(ct)); Assert.Single(await db.RepositoryPublications.ToArrayAsync(ct));
            Assert.Single(await db.DependencyProjections.ToArrayAsync(ct));
            // The accepted-build event requests a job of the fleet subscription and of the intelligence subscription.
            Assert.Equal((1, 1), (await WorkCount(db), await IntelligenceCount(db)));
            Assert.Equal(0, await ProjectionRequests(db, ct));
            Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync(ct));
        }, db => db.ChangeTracker.Entries<IndexBuild>().Any(x => x.Entity.State == IndexBuildState.Accepted));
        await using var control = await ControlAsync(forge, fault); var (_, input) = await AssignAsync(forge, control);
        Assert.Equal(CompletionDecision.Received, (await CompleteAsync(control, input)).Decision);
        await Assert.ThrowsAsync<InjectedCommitFailure>(() => control.ProcessCompletionsAsync(TestContext.Current.CancellationToken)); Assert.True(fault.Observed);
        await using (var db = forge.Identity.TenantDb())
        {
            Assert.Equal(IndexBuildState.Running, (await db.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
            Assert.NotNull((await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).CompletionId);
            Assert.Equal(IndexAttemptState.Completing, (await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
            Assert.Empty(await db.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await db.RepositoryPublications.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Empty(await db.DependencyProjections.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Equal(0, await IntelligenceCount(db));
            Assert.Empty(await db.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Equal(0, await WorkCount(db));
        }
        await control.RestartAsync();
        await ValidationClaims.ExpireAsync(control, TestContext.Current.CancellationToken);
        Assert.Equal(CompletionDecision.Received, (await CompleteAsync(control, input)).Decision);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("expiry", false)] [InlineData("incarnation", false)] [InlineData("delete", false)] [InlineData("disabled", false)]
    [InlineData("generation", false)] [InlineData("tenant", false)]
    [InlineData("expiry", true)] [InlineData("incarnation", true)] [InlineData("delete", true)] [InlineData("disabled", true)]
    [InlineData("generation", true)] [InlineData("tenant", true)]
    public async Task Receipt_survives_worker_fences_and_obeys_product_fences(string scenario, bool afterValidation)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var probe = new ProductConnectionProbe(forge.RuntimeConnectionString, forge.Identity.Database.ConnectionString);
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, observed: probe.ConnectionString);
        var (node, input) = await AssignAsync(forge, control);
        FinalizeEngineCompletion? commit = null;
        if (afterValidation)
        {
            Assert.Equal(CompletionDecision.Received, (await CompleteAsync(control, input)).Decision);
            var claim = Assert.Single(await ValidationClaims.ClaimAsync(control, cancellationToken: TestContext.Current.CancellationToken));
            await Eventual.UntilAsync(async () => await probe.OpenConnectionsAsync() == 0, "server observation of released product sessions", TimeSpan.FromSeconds(1));
            var artifacts = await control.Artifacts.Storage.ValidateAsync(input.Manifest, control.Artifacts.Content, "shared", control.Artifacts.Prefix, true, TestContext.Current.CancellationToken);
            await Eventual.UntilAsync(async () => await probe.OpenConnectionsAsync() == 0, "server observation of released product sessions", TimeSpan.FromSeconds(1));
            commit = new() { Claim = claim, Result = CompletionProcessingResult.Accepted, Artifacts = artifacts };
        }
        if (scenario == "expiry") await BuildLeaseRecords.ExpireLeasesAsync(control, TestContext.Current.CancellationToken);
        else if (scenario == "incarnation") { node.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid()); await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: TestContext.Current.CancellationToken); }
        else
        {
            await using var db = forge.Identity.TenantDb(); var repository = await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            switch (scenario)
            {
                case "delete": repository.Lifecycle = RepositoryLifecycle.Deleting; break;
                case "disabled": repository.IndexingEnabled = false; break;
                case "generation": repository.DesiredGeneration++; break;
                case "tenant": (await db.Tenants.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State = TenantState.Suspended; break;
            }
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        if (commit is null) Assert.Equal(CompletionDecision.Fenced, (await CompleteAsync(control, input)).Decision);
        else Assert.True(await control.Destination.InvokeSystemAsync(commit, TestContext.Current.CancellationToken));
        await using var verify = forge.Identity.TenantDb();
        if (afterValidation && scenario is "expiry" or "incarnation") Assert.Equal(5, await verify.IndexArtifacts.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        else
        {
            Assert.Empty(await verify.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await verify.RepositoryPublications.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            if (afterValidation) Assert.Equal(IndexAttemptState.Revoked, (await verify.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
            else Assert.Null((await verify.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).CompletionId);
        }
    }

    // A received worker failure records one terminal outcome and delayed retry; exact replay stays stable when the next attempt is assigned.
    [Fact]
    public async Task Failed_attempt_is_durable_idempotent_and_retries_with_a_new_attempt_after_backoff()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var (node, input) = await AssignAsync(forge, control); input.Failure = new() { Kind = BuildFailureKind.Storage };
        Assert.Equal(CompletionDecision.Received, (await CompleteAsync(control, input)).Decision);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(CompletionDecision.FailureRecorded, (await CompleteAsync(control, input)).Decision);
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        var claim = new ClaimBuildsRequest { Node = node.Node, AvailableSlots = 1 };
        Assert.Empty((await client.ClaimBuildsAsync(claim, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments);
        // The failure returned the build to pending, due after the retry backoff.
        await using (var pending = forge.Identity.TenantDb())
            Assert.Equal(IndexBuildState.Pending, (await pending.IndexBuilds.SingleAsync(TestContext.Current.CancellationToken)).State);
        var backoff = await BuildLeaseRecords.ReadAsync(control, TestContext.Current.CancellationToken);
        Assert.InRange(backoff.DueAt!.Value - backoff.ReadAt, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));
        // Age the build past its due time; a host clock cannot authorize an early retry.
        await BuildLeaseRecords.DueAsync(control, TestContext.Current.CancellationToken);
        await control.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 1 }, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var next = Assert.Single((await client.ClaimBuildsAsync(claim, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments);
        Assert.Equal(2U, next.Content.Build.Attempt);
        Assert.Equal(CompletionDecision.FailureRecorded, (await CompleteAsync(control, input)).Decision);
        await using var db = forge.Identity.TenantDb(); Assert.Empty(await db.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, await WorkCount(db));
        var commit = (await db.IndexBuilds.SingleAsync(TestContext.Current.CancellationToken)).PinnedCommit;
        Assert.Equal($$"""{"attempt":1,"commit":"{{commit}}","failureKind":"storage"}""", AuditJson.Canonical((await db.AuditEvents
            .SingleAsync(x => x.Action == "indexing.attempt.failed", TestContext.Current.CancellationToken)).Detail));
    }
    private static Task<int> WorkCount(CorfedoDbContext db) =>
        Corfedo.Testing.Hosting.Events.EventJobs.PublishedAsync(db, Corfedo.Features.Fleet.Reconciliation.FleetSubscriptions.BuildAccepted);
    private static Task<int> IntelligenceCount(CorfedoDbContext db) => Corfedo.Testing.Hosting.Events.EventJobs.PublishedAsync(db, Corfedo.Intelligence.Dependencies.Projection.IntelligenceSubscriptions.BuildAccepted);
    private static Task<int> ProjectionRequests(CorfedoDbContext db, CancellationToken ct) => db.Database.SqlQuery<int>(
        $"SELECT count(*)::int AS \"Value\" FROM work.jobs WHERE definition = {Corfedo.Intelligence.Dependencies.DependencyProjection.Definition.Key} AND state = 0").SingleAsync(ct);

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task PostgreSQL_rejects_artifact_publication_and_projection_ownership_mismatches(bool otherTenant)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var (_, input) = await AssignAsync(forge, control);
        var originalBuild = EngineGuid.FromBytes(input.Authority.Build.BuildId);
        var tenant = otherTenant ? forge.Identity.OtherTenant : forge.Identity.Tenant;
        var repository = await CatalogTestData.AddRepositoryAsync(forge.Identity, tenant, "other");
        var ownedBuild = Guid.NewGuid();
        await using (var setup = forge.Identity.TenantDb(tenant))
        {
            setup.IndexBuilds.Add(new() { BuildId = ownedBuild, TenantId = tenant, RepositoryId = repository, Generation = 1,
                RequestIdempotencyKey = Guid.NewGuid(), RequestedBy = forge.Identity.Actor, ConfigurationRevision = 1,
                SettingsHash = new byte[32], WorkspaceInputsHash = new byte[32], PolicyHash = new byte[32], ArtifactFormat = 1, PinnedCommit = new string('b', 40), RequestedAt = control.Clock.GetUtcNow() });
            await setup.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        foreach (var member in new[] { "artifact", "target", "serving", "desired", "applied" })
        {
            await using var db = forge.Identity.SystemDb();
            switch (member)
            {
                case "artifact": db.IndexArtifacts.Add(new() { BuildId = originalBuild, AttemptNumber = 1, TenantId = tenant, RepositoryId = repository,
                    ArtifactId = Guid.NewGuid(), Kind = IndexArtifactKind.BuildManifest, ContentHash = new byte[32], SizeBytes = 1, FormatVersion = 1,
                    StorageBackend = "accepted", StorageKey = "test" }); break;
                case "target": db.RepositoryPublications.Add(new() { TenantId = tenant, RepositoryId = repository, TargetBuildId = originalBuild }); break;
                case "serving": db.RepositoryPublications.Add(new() { TenantId = tenant, RepositoryId = repository, TargetBuildId = ownedBuild, ServingBuildId = originalBuild,
                    ServingCommittedAt = DateTimeOffset.UtcNow }); break;
                case "desired": db.DependencyProjections.Add(new() { TenantId = tenant, RepositoryId = repository, DesiredBuildId = originalBuild }); break;
                case "applied": db.DependencyProjections.Add(new() { TenantId = tenant, RepositoryId = repository, DesiredBuildId = ownedBuild, AppliedBuildId = originalBuild }); break;
            }
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        }
    }
}
