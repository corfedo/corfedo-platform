using System.Data.Common;
using System.Text.Json.Nodes;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Data.Execution;
using Corfedo.Intelligence.Dependencies;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Runtime.Audit;
using Corfedo.Testing.Execution;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Corfedo.Contracts.Repositories;
using Corfedo.Testing.Hosting.Events;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Testing.Postgres;
using Corfedo.Intelligence.Dependencies.Projection;
using Corfedo.Intelligence.Vulnerabilities.Analysis;
using Corfedo.Intelligence.Dependencies.Packages;

namespace Corfedo.Intelligence.Tests.Dependencies;

[Trait("Category", "Integration")]
public sealed class DependencyProjectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Acceptance and cutover publish events to the intelligence subscriptions, which request projection; the serving build
    // is projected first and keeps its version beside the newer applied build.
    [Fact]
    public async Task Acceptance_and_cutover_request_projection_and_the_serving_build_is_projected_beside_the_desired_build()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        var first = await f.AcceptAsync();
        Assert.Empty(await RequestsAsync(f));
        Assert.Equal(first.TargetBuildId, Assert.Single(await EventJobs.TakeAsync(f.Forge, IntelligenceSubscriptions.BuildAccepted, 1)).BuildId);
        await SubscribeAsync(f, new() { TenantId = f.Tenant, RepositoryId = f.RepositoryId });
        var request = Assert.Single(await RequestsAsync(f));
        Assert.Equal((f.Tenant.ToString("D"), $"{f.RepositoryId}", false, false), (request.Partition, request.SubjectId!, request.Running, request.FollowUp));
        await DeleteRequestsAsync(f);
        await f.ReconcileAsync(first); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(first));
        Assert.Equal(f.RepositoryId, Assert.Single(await EventJobs.TakeAsync(f.Forge, IntelligenceSubscriptions.BuildPublished, 1)).RepositoryId);
        await SubscribeAsync(f, new() { TenantId = f.Tenant, RepositoryId = f.RepositoryId });
        Assert.False(Assert.Single(await RequestsAsync(f)).Running);

        var second = await f.AcceptAsync();
        await using var db2 = Db(f);
        Assert.Equal([first.TargetBuildId, second.TargetBuildId], await DependencyProjection.TargetsAsync(db2, f.RepositoryId, Ct));
        await using var job = await RunningJobAsync(f);
        Assert.True(await DependencyProjection.ApplyAsync(db2, job.Run, f.Tenant, f.RepositoryId, second.TargetBuildId, Output(), Ct));
        Assert.True(await DependencyProjection.ApplyAsync(db2, job.Run, f.Tenant, f.RepositoryId, first.TargetBuildId, Output(), Ct));
        Assert.False(await DependencyProjection.ApplyAsync(db2, job.Run, f.Tenant, f.RepositoryId, first.TargetBuildId, Output(), Ct));
        Assert.Empty(await DependencyProjection.TargetsAsync(db2, f.RepositoryId, Ct));
        Assert.Equal(0, await DependencyProjection.FinishAsync(db2, f.Forge.Jobs.Operations, job.Run, f.Tenant, f.RepositoryId, Ct));
        await using var check = f.Forge.Identity.TenantDb();
        var projection = await check.DependencyProjections.SingleAsync(Ct);
        Assert.Equal((second.TargetBuildId, second.TargetBuildId, ProjectionProcessingState.Applied), (projection.DesiredBuildId, projection.AppliedBuildId!.Value, projection.ProcessingState));
        Assert.Equal(new[] { first.TargetBuildId, second.TargetBuildId }.Order(), (await check.DependencyProjectionVersions.Select(x => x.BuildId).ToArrayAsync(Ct)).Order());
    }

    // Only the projection run requests vulnerability analysis and the package directory update, when they do not match the
    // serving build: not before cutover, from the run the cutover requests when the build was projected earlier, from the run
    // that projects the build when the cutover came first, and not again once both are current.
    [Fact]
    public async Task The_projection_run_requests_the_serving_builds_analyses_whichever_of_projection_and_cutover_comes_first()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        (string, string)[] expected = [(PackageDirectoryRollup.Definition.Key, $"{f.RepositoryId}"), (VulnerabilityAnalysis.Definition.Key, $"{f.Tenant:D}")];
        var first = await f.AcceptAsync(dependencies: DependencyPayloads.Sample());
        Assert.Equal(JobResultKind.Completed, (await RunAsync(f)).Kind);
        Assert.Empty(await FollowUpsAsync(f));

        await f.ReconcileAsync(first); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(first));
        await SubscribeAsync(f, new() { TenantId = f.Tenant, RepositoryId = f.RepositoryId });
        Assert.Empty(await FollowUpsAsync(f));
        Assert.Equal(JobResultKind.Completed, (await RunAsync(f)).Kind);
        Assert.Equal(expected, await FollowUpsAsync(f));

        await DeleteFollowUpsAsync(f);
        var second = await f.AcceptAsync(dependencies: DependencyPayloads.Sample());
        await f.ReconcileAsync(second); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(second));
        Assert.Empty(await FollowUpsAsync(f));
        Assert.Equal(JobResultKind.Completed, (await RunAsync(f)).Kind);
        Assert.Equal(expected, await FollowUpsAsync(f));

        await DeleteFollowUpsAsync(f);
        await using (var db = Db(f))
        await using (var job = await RunningJobAsync(f))
        {
            Assert.Equal(JobResultKind.Completed, (await new VulnerabilityAnalysisExecutor(db, new(), new AuditLog(TimeProvider.System), f.Forge.Jobs.Operations)
                .RunAsync(new(), job.Run, Ct)).Result!.Kind);
            Assert.True(await PackageDirectoryRollup.UpdateAsync(db, job.Run, f.Tenant, f.RepositoryId, Ct));
        }
        await DeleteFollowUpsAsync(f);
        Assert.Equal(JobResultKind.Completed, (await RunAsync(f)).Kind);
        Assert.Empty(await FollowUpsAsync(f));
    }

    // The executor reads the accepted artifacts and stores every row of the payload, numbered by payload position.
    [Fact]
    public async Task The_executor_projects_the_accepted_artifact_and_prunes_superseded_versions_without_targets()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var payload = DependencyPayloads.Sample();
        payload["requirements"]![2]!["supplied"] = new JsonObject
        {
            ["value"] = "^1.3.0", ["path"] = "package.json", ["property"] = "leftPad"
        };
        payload["requirements"]![2]!["condition"] = "'$(Configuration)' == 'Debug'";
        payload["requirements"]![3]!["reference_kind"] = null; payload["requirements"]![3]!["reference"] = null;
        payload["requirements"]![3]!["gap"] = new JsonObject { ["kind"] = "unresolved_property", ["detail"] = "a.version" };
        var first = await f.AcceptAsync(dependencies: payload);
        Assert.Equal(JobResultKind.Completed, (await RunAsync(f)).Kind);

        await using (var check = f.Forge.Identity.TenantDb())
        {
            Assert.Equal(DependencyProjectionOutcome.Applied, (await check.DependencyProjectionVersions.SingleAsync(Ct)).Outcome);
            var files = await check.DependencyFiles.OrderBy(x => x.FileOrdinal).ToArrayAsync(Ct);
            Assert.Equal([DependencyFileOutcome.Malformed, DependencyFileOutcome.Parsed, DependencyFileOutcome.Parsed, DependencyFileOutcome.Parsed], files.Select(x => x.Outcome));
            Assert.Equal((DependencyFileKind.Checksums, "go-sum", 120L), (files[1].Kind, files[1].Format, files[1].Bytes));
            var packages = await check.DependencyPackages.OrderBy(x => x.PackageOrdinal).ToArrayAsync(Ct);
            Assert.Equal(["4.17.21", "4.17.20", "1.0.0"], packages.Select(x => x.Version));
            Assert.Equal((DependencySourceKind.Git, DependencyReferenceKind.Commit, "4c129667e3a3f4f8d6d4c0b2d9c6f0a1b2c3e88f"),
                (packages[2].SourceKind!.Value, packages[2].ReferenceKind!.Value, packages[2].Reference));
            var requirements = await check.DependencyRequirements.OrderBy(x => x.RequirementOrdinal).ToArrayAsync(Ct);
            Assert.Equal([0, 1, null, null], requirements.Select(x => x.ResolvedPackageOrdinal));
            Assert.Equal([null, 2, 2, null], requirements.Select(x => x.FromPackageOrdinal));
            Assert.Equal([DependencyStrength.Strict, DependencyStrength.Strict, DependencyStrength.Strict, null], requirements.Select(x => x.Strength));
            Assert.Equal([null, "4.17.20", null, null], requirements.Select(x => x.Version));
            Assert.Equal(("^1.3.0", "package.json", "leftPad", "'$(Configuration)' == 'Debug'"),
                (requirements[2].SuppliedValue!, requirements[2].SuppliedPath!, requirements[2].SuppliedProperty!, requirements[2].Condition!));
            Assert.Equal((DependencyGapKind.UnresolvedProperty, "a.version"), (requirements[3].GapKind!.Value, requirements[3].GapDetail!));
            Assert.All(requirements.Where(x => x.RequirementOrdinal != 2), x => Assert.Null(x.SuppliedValue));
            var hashes = await check.DependencyHashes.OrderBy(x => x.HashOrdinal).ToArrayAsync(Ct);
            Assert.Equal([DependencyHashKind.GoModuleH1, DependencyHashKind.GoModH1, DependencyHashKind.NpmIntegrity, DependencyHashKind.NpmIntegrity], hashes.Select(x => x.Kind));
            Assert.Equal([null, null, 0, 0], hashes.Select(x => x.PackageOrdinal));
            Assert.Equal(("github.com/x/lib", "v1.2.0"), (hashes[0].Name!, hashes[0].Version!));
            Assert.Equal("web", (await check.PublishedDependencyPackages.SingleAsync(Ct)).Name);
        }

        // A version the desired build supersedes stays until a run prunes it, even a run with nothing to project.
        var second = await f.AcceptAsync();
        await using (var db = Db(f)) await using (var job = await RunningJobAsync(f)) Assert.True(await DependencyProjection.ApplyAsync(db, job.Run, f.Tenant, f.RepositoryId, second.TargetBuildId, Output(), Ct));
        await using (var db = Db(f))
        {
            Assert.Empty(await DependencyProjection.TargetsAsync(db, f.RepositoryId, Ct));
            Assert.Equal(2, await db.DependencyProjectionVersions.CountAsync(Ct));
        }
        Assert.Equal(JobResultKind.Completed, (await RunAsync(f)).Kind);
        await using var after = f.Forge.Identity.TenantDb();
        Assert.Equal([second.TargetBuildId], await after.DependencyProjectionVersions.Select(x => x.BuildId).ToArrayAsync(Ct));
        Assert.Empty(await after.DependencyHashes.Where(x => x.BuildId == first.TargetBuildId).ToArrayAsync(Ct));
    }

    // An unsupported schema records the checkpoint only and stays a target; an invalid artifact gets a permanent failed version;
    // a storage fault retries and writes nothing.
    [Fact]
    public async Task Unsupported_invalid_and_unreadable_artifacts_follow_their_failure_rules()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var unsupported = await f.AcceptAsync(dependencies: new JsonObject { ["schema_version"] = 2, ["files"] = new JsonArray() });
        Assert.Equal(JobResultKind.Completed, (await RunAsync(f)).Kind);
        await using (var check = f.Forge.Identity.TenantDb())
        {
            Assert.Empty(await check.DependencyProjectionVersions.ToArrayAsync(Ct));
            var projection = await check.DependencyProjections.SingleAsync(Ct);
            Assert.Equal((unsupported.TargetBuildId, ProjectionProcessingState.Pending, DependencyProjection.UnsupportedSchema),
                (projection.DesiredBuildId, projection.ProcessingState, projection.LastError!));
        }
        await using (var db = Db(f)) Assert.Equal([unsupported.TargetBuildId], await DependencyProjection.TargetsAsync(db, f.RepositoryId, Ct));

        var invalid = DependencyPayloads.Empty(); invalid["exact"] = true;
        var failed = await f.AcceptAsync(dependencies: invalid);
        Assert.Equal(JobResultKind.Completed, (await RunAsync(f)).Kind);
        await using (var check = f.Forge.Identity.TenantDb())
        {
            var version = await check.DependencyProjectionVersions.SingleAsync(Ct);
            Assert.Equal((failed.TargetBuildId, DependencyProjectionOutcome.Failed, DependencyProjection.InvalidArtifact), (version.BuildId, version.Outcome, version.Error!));
            var projection = await check.DependencyProjections.SingleAsync(Ct);
            Assert.Equal((ProjectionProcessingState.Failed, (Guid?)null), (projection.ProcessingState, projection.AppliedBuildId));
            Assert.Empty(await check.DependencyFiles.ToArrayAsync(Ct));
        }

        var unreadable = await f.AcceptAsync(dependencies: DependencyPayloads.Sample());
        await using (var check = f.Forge.Identity.TenantDb())
        {
            var key = await check.IndexArtifacts.Where(x => x.BuildId == unreadable.TargetBuildId && x.Kind == IndexArtifactKind.Dependencies)
                .Select(x => x.StorageKey).SingleAsync(Ct);
            File.Delete(Path.Combine(f.Control.Artifacts.Root, key));
        }
        var retry = await RunAsync(f);
        Assert.Equal((JobResultKind.Retry, "artifact_storage"), (retry.Kind, retry.Code!));
        await using var last = f.Forge.Identity.TenantDb();
        Assert.Equal([failed.TargetBuildId], await last.DependencyProjectionVersions.Select(x => x.BuildId).ToArrayAsync(Ct));
        Assert.Equal(ProjectionProcessingState.Pending, (await last.DependencyProjections.SingleAsync(Ct)).ProcessingState);
    }

    // Reconciliation finds missing and stale projections of active tenants and requests nothing for a suspended tenant.
    [Fact]
    public async Task Reconciliation_requests_missing_and_stale_projections_of_active_tenants_only()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var first = await f.AcceptAsync();
        await DeleteRequestsAsync(f);
        Assert.Equal((f.Tenant, $"{f.RepositoryId}"), Assert.Single(await ReconcileAsync(f)));

        await DeleteRequestsAsync(f);
        await SetTenantStateAsync(f, TenantState.Suspended);
        Assert.Empty(await ReconcileAsync(f));
        await using (var db = Db(f))
        await using (var job = await RunningJobAsync(f))
            Assert.False(await DependencyProjection.ApplyAsync(db, job.Run, f.Tenant, f.RepositoryId, first.TargetBuildId, Output(), Ct));
        await SetTenantStateAsync(f, TenantState.Active);
        Assert.Single(await ReconcileAsync(f));

        await DeleteRequestsAsync(f);
        Assert.Equal(JobResultKind.Completed, (await RunAsync(f)).Kind);
        Assert.Empty(await ReconcileAsync(f));

        var second = await f.AcceptAsync();
        await using (var db = Db(f)) await using (var job = await RunningJobAsync(f)) Assert.True(await DependencyProjection.ApplyAsync(db, job.Run, f.Tenant, f.RepositoryId, second.TargetBuildId, Output(), Ct));
        await DeleteRequestsAsync(f);
        Assert.Single(await ReconcileAsync(f));
    }

    // More than a batch of repositories whose desired build awaits a newer decoder match every run; one run still requests
    // every matching repository, including those after the first full batch.
    [Fact]
    public async Task One_reconciliation_run_reaches_repositories_after_a_full_batch_that_projection_cannot_satisfy()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        await f.AcceptAsync(dependencies: new JsonObject { ["schema_version"] = 2, ["files"] = new JsonArray() });
        Assert.Equal(JobResultKind.Completed, (await RunAsync(f)).Kind);
        var last = await CloneRepositoryAsync(f, DependencyReconciliationExecutor.BatchSize);
        await DeleteRequestsAsync(f);

        var requested = (await ReconcileAsync(f)).Select(x => long.Parse(x.Item2)).Order();
        Assert.Equal(Enumerable.Range(0, (int)(last - f.RepositoryId) + 1).Select(x => f.RepositoryId + x), requested);
    }

    // A run that fails after its first batch committed keeps that batch's requests and leaves none for the failed batch; the
    // retry starts from the first repository, and repeated requests merge into the outstanding jobs.
    [Fact]
    public async Task A_reconciliation_run_failing_after_its_first_batch_is_retried_without_duplicate_requests()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        await f.AcceptAsync(dependencies: new JsonObject { ["schema_version"] = 2, ["files"] = new JsonArray() });
        Assert.Equal(JobResultKind.Completed, (await RunAsync(f)).Kind);
        var last = await CloneRepositoryAsync(f, DependencyReconciliationExecutor.BatchSize);
        await DeleteRequestsAsync(f);

        var options = new DbContextOptionsBuilder<CorfedoDbContext>(ProductDatabaseOptions.Create(f.Forge.Identity.Database.ConnectionString))
            .AddInterceptors(new FailingTransaction(2)).Options;
        await using (var failing = new CorfedoDbContext(options, new() { Kind = DatabaseAccessKind.System }))
        await using (var job = await HoldAsync(f, null))
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await new DependencyReconciliationExecutor(failing, f.Forge.Jobs.Operations)
                .RunAsync(new(), job.Run, Ct));
        var committed = await RequestIdsAsync(f);
        Assert.Equal(DependencyReconciliationExecutor.BatchSize, committed.Count);
        Assert.DoesNotContain(last, committed.Keys);

        await ReconcileAsync(f);
        var retried = await RequestIdsAsync(f);
        Assert.Equal(Enumerable.Range(0, (int)(last - f.RepositoryId) + 1).Select(x => f.RepositoryId + x), retried.Keys.Order());
        Assert.All(committed, x => Assert.Equal(x.Value, retried[x.Key]));
    }

    [Fact]
    public async Task A_lost_lease_rolls_back_output_and_checkpoint_together_and_installed_versions_stay_distinct()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var build = await f.AcceptAsync();
        await using (var lost = await f.Forge.Jobs.HoldAsync(f.Tenant, Ct))
        {
            await lost.LoseAsync(Ct);
            await using var db = Db(f);
            await Assert.ThrowsAsync<LeaseLostException>(() => DependencyProjection.ApplyAsync(db, lost.Run, f.Tenant, f.RepositoryId, build.TargetBuildId,
                Output(), Ct));
        }
        await using var job = await RunningJobAsync(f);
        await using (var check = f.Forge.Identity.TenantDb())
        {
            Assert.Empty(await check.DependencyProjectionVersions.ToArrayAsync(Ct)); Assert.Empty(await check.DependencyPackages.ToArrayAsync(Ct));
            var pending = await check.DependencyProjections.SingleAsync(Ct);
            Assert.Equal((null, ProjectionProcessingState.Pending), (pending.AppliedBuildId, pending.ProcessingState));
        }

        await using (var db = Db(f)) Assert.True(await DependencyProjection.ApplyAsync(db, job.Run, f.Tenant, f.RepositoryId, build.TargetBuildId, Output(), Ct));
        await using var after = f.Forge.Identity.TenantDb();
        Assert.Equal(DependencyProjectionOutcome.Applied, (await after.DependencyProjectionVersions.SingleAsync(Ct)).Outcome);
        Assert.Equal(build.TargetBuildId, (await after.DependencyProjections.SingleAsync(Ct)).AppliedBuildId);
        Assert.Equal(["4.17.20", "4.17.21"], (await after.DependencyPackages.Where(x => x.Name == "lodash").Select(x => x.Version).ToArrayAsync(Ct)).Order());
        Assert.Equal([1, 2, null], await after.DependencyRequirements.OrderBy(x => x.RequirementOrdinal).Select(x => x.ResolvedPackageOrdinal).ToArrayAsync(Ct));
        Assert.Single(await after.DependencyFiles.ToArrayAsync(Ct)); Assert.Single(await after.PublishedDependencyPackages.ToArrayAsync(Ct));
        Assert.Single(await after.DependencyHashes.ToArrayAsync(Ct));
    }

    // Only the current desired build becomes applied; superseded versions are pruned with their evidence, and a failed
    // projection keeps the last applied build.
    [Fact]
    public async Task A_stale_build_cannot_replace_a_newer_applied_build_and_superseded_versions_are_pruned()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var first = await f.AcceptAsync(); var second = await f.AcceptAsync();
        await using var job = await RunningJobAsync(f);
        await using (var db = Db(f))
        {
            Assert.Equal([second.TargetBuildId], await DependencyProjection.TargetsAsync(db, f.RepositoryId, Ct));
            Assert.True(await DependencyProjection.ApplyAsync(db, job.Run, f.Tenant, f.RepositoryId, second.TargetBuildId, Output(), Ct));
            Assert.False(await DependencyProjection.ApplyAsync(db, job.Run, f.Tenant, f.RepositoryId, first.TargetBuildId, Output(), Ct));
        }
        var third = await f.AcceptAsync();
        await using (var db = Db(f)) Assert.True(await DependencyProjection.ApplyAsync(db, job.Run, f.Tenant, f.RepositoryId, third.TargetBuildId, Output(), Ct));
        var fourth = await f.AcceptAsync();
        await using (var db = Db(f))
        {
            Assert.True(await DependencyProjection.ApplyAsync(db, job.Run, f.Tenant, f.RepositoryId, fourth.TargetBuildId, new() { Error = DependencyProjection.InvalidArtifact }, Ct));
            Assert.Equal(1, await DependencyProjection.FinishAsync(db, f.Forge.Jobs.Operations, job.Run, f.Tenant, f.RepositoryId, Ct));
        }

        await using var check = f.Forge.Identity.TenantDb();
        var projection = await check.DependencyProjections.SingleAsync(Ct);
        Assert.Equal((fourth.TargetBuildId, third.TargetBuildId, ProjectionProcessingState.Failed, DependencyProjection.InvalidArtifact),
            (projection.DesiredBuildId, projection.AppliedBuildId!.Value, projection.ProcessingState, projection.LastError!));
        var versions = await check.DependencyProjectionVersions.ToDictionaryAsync(x => x.BuildId, x => x.Outcome, Ct);
        Assert.Equal(new Dictionary<Guid, DependencyProjectionOutcome> { [third.TargetBuildId] = DependencyProjectionOutcome.Applied,
            [fourth.TargetBuildId] = DependencyProjectionOutcome.Failed }, versions);
        Assert.Equal([third.TargetBuildId], await check.DependencyPackages.Select(x => x.BuildId).Distinct().ToArrayAsync(Ct));
    }

    // The deletion event's subscriber cancels the outstanding request.
    [Fact]
    public async Task Deletion_cancels_the_outstanding_request_and_its_fence_blocks_a_running_projection()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var build = await f.AcceptAsync();
        await EventJobs.TakeAsync(f.Forge, IntelligenceSubscriptions.BuildAccepted, 1);
        await SubscribeAsync(f, new() { TenantId = f.Tenant, RepositoryId = f.RepositoryId });
        await using var job = await RunningJobAsync(f);
        long revision;
        await using (var db = f.Forge.Identity.TenantDb()) revision = (await db.Repositories.SingleAsync(Ct)).Revision;
        await f.Forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = f.RepositoryId, ExpectedRevision = revision }, f.Forge.Identity.Authority, Ct);
        Assert.Equal(f.RepositoryId, Assert.Single(await EventJobs.TakeAsync(f.Forge, IntelligenceSubscriptions.DeletionRequested, 1)).RepositoryId);
        await using (var db = Db(f))
            Assert.True(await new CancelRepositoryProjectionHandler(db, f.Forge.Jobs.Operations).Handle(new() { TenantId = f.Tenant, RepositoryId = f.RepositoryId }, Ct));

        Assert.Empty(await RequestsAsync(f));
        await using (var db = Db(f))
        {
            Assert.Empty(await DependencyProjection.TargetsAsync(db, f.RepositoryId, Ct));
            Assert.False(await DependencyProjection.ApplyAsync(db, job.Run, f.Tenant, f.RepositoryId, build.TargetBuildId, Output(), Ct));
        }
        await using var check = f.Forge.Identity.TenantDb();
        Assert.Empty(await check.DependencyProjectionVersions.ToArrayAsync(Ct));
    }

    // The deletion commit makes the intent visible; until then cleanup finds nothing. Cleanup removes evidence and checkpoint
    // only and leaves artifact cleanup pending; a full batch requests the tenant job again.
    [Fact]
    public async Task Cleanup_runs_only_after_the_deletion_commits_and_removes_the_projection()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var build = await f.AcceptAsync();
        await using (var db = Db(f)) await using (var job = await RunningJobAsync(f)) Assert.True(await DependencyProjection.ApplyAsync(db, job.Run, f.Tenant, f.RepositoryId, build.TargetBuildId, Output(), Ct));
        var options = new DependencyCleanupLimits();

        await using (var deletion = f.Forge.Identity.TenantDb())
        await using (var transaction = await deletion.Database.BeginTransactionAsync(Ct))
        {
            var repository = await deletion.Repositories.SingleAsync(Ct);
            repository.Lifecycle = RepositoryLifecycle.Deleting; repository.Revision++;
            deletion.RepositoryCleanupIntents.Add(new() { TenantId = f.Tenant, RepositoryId = f.RepositoryId, FenceRevision = repository.Revision, RequestedAt = DateTimeOffset.UtcNow });
            await deletion.SaveChangesAsync(Ct);
            await using (var installation = f.Forge.Identity.SystemDb())
            await using (var job = await HoldAsync(f, null))
                Assert.Equal(JobResultKind.Completed, (await new DependencyCleanupExecutor(installation, options, f.Forge.Jobs.Operations)
                    .RunAsync(new(), job.Run, Ct)).Result!.Kind);
            await using (var tenant = Db(f))
            await using (var job = await HoldAsync(f, f.Tenant))
                await new TenantDependencyCleanupExecutor(tenant, options, f.Forge.Jobs.Operations).RunAsync(new(), job.Run, Ct);
            Assert.Empty(await CleanupRequestsAsync(f));
            await using var during = Db(f);
            Assert.Single(await during.DependencyProjectionVersions.ToArrayAsync(Ct));
            await transaction.CommitAsync(Ct);
        }

        await using (var installation = f.Forge.Identity.SystemDb())
        await using (var job = await HoldAsync(f, null))
            await new DependencyCleanupExecutor(installation, options, f.Forge.Jobs.Operations).RunAsync(new(), job.Run, Ct);
        var child = Assert.Single(await CleanupRequestsAsync(f));
        Assert.Equal((f.Tenant.ToString("D"), f.Tenant.ToString("D")), (child.Partition, child.SubjectId!));
        await f.Forge.Jobs.ClearAsync(DependencyCleanup.TenantDefinition, Ct);
        // The batch of one is full, so the tenant job requests its next run.
        await using (var tenant = Db(f))
        await using (var job = await HoldAsync(f, f.Tenant))
            Assert.Equal(JobResultKind.Completed, (await new TenantDependencyCleanupExecutor(tenant, options with { RepositoryBatchSize = 1 }, f.Forge.Jobs.Operations)
                .RunAsync(new(), job.Run, Ct)).Result!.Kind);
        var next = Assert.Single(await CleanupRequestsAsync(f));
        Assert.Equal((f.Tenant.ToString("D"), f.Tenant.ToString("D")), (next.Partition, next.SubjectId!));

        await using var check = f.Forge.Identity.TenantDb();
        Assert.Empty(await check.DependencyProjectionVersions.ToArrayAsync(Ct)); Assert.Empty(await check.DependencyPackages.ToArrayAsync(Ct));
        Assert.Empty(await check.DependencyRequirements.ToArrayAsync(Ct)); Assert.Empty(await check.DependencyHashes.ToArrayAsync(Ct));
        Assert.Empty(await check.DependencyFiles.ToArrayAsync(Ct)); Assert.Empty(await check.DependencyProjections.ToArrayAsync(Ct));
        var intent = await check.RepositoryCleanupIntents.SingleAsync(Ct);
        Assert.False(intent.ProjectionCleanupPending); Assert.True(intent.ArtifactCleanupPending);
        Assert.Single(await check.IndexBuilds.ToArrayAsync(Ct));
    }

    [Fact]
    public async Task Another_tenant_sees_none_of_the_evidence()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var build = await f.AcceptAsync();
        await using (var db = Db(f)) await using (var job = await RunningJobAsync(f)) Assert.True(await DependencyProjection.ApplyAsync(db, job.Run, f.Tenant, f.RepositoryId, build.TargetBuildId, Output(), Ct));
        var other = f.Forge.Identity.OtherTenant;
        foreach (var db in new[] { f.Forge.Identity.TenantDb(other), Db(f, other) })
            await using (db)
            {
                Assert.Empty(await db.DependencyProjections.ToArrayAsync(Ct)); Assert.Empty(await db.DependencyProjectionVersions.ToArrayAsync(Ct));
                Assert.Empty(await db.DependencyFiles.ToArrayAsync(Ct)); Assert.Empty(await db.DependencyPackages.ToArrayAsync(Ct));
                Assert.Empty(await db.DependencyRequirements.ToArrayAsync(Ct)); Assert.Empty(await db.DependencyHashes.ToArrayAsync(Ct));
                Assert.Empty(await db.PublishedDependencyPackages.ToArrayAsync(Ct));
            }
        await using var owner = f.Forge.Identity.TenantDb();
        Assert.Equal(3, await owner.DependencyPackages.CountAsync(Ct));
    }

    // A lockfile installing two versions of lodash under an app package: two requirements resolve, one stays unresolved.
    private static DependencyProjectionOutput Output() => new()
    {
        Files = [new() { FileOrdinal = 0, Path = "package-lock.json", Ecosystem = DependencyEcosystem.Npm, Kind = DependencyFileKind.Lockfile,
            Format = "npm-lock-v3", Bytes = 100, Outcome = DependencyFileOutcome.Parsed }],
        Packages = [Installed(0, "app", "1.0.0", true), Installed(1, "lodash", "4.17.21", true), Installed(2, "lodash", "4.17.20", false)],
        Requirements =
        [
            Required(0, 0, "lodash", "^4.17.21", 1), Required(1, 1, "lodash", "^4.17.0", 2), Required(2, 1, "left-pad", "^1.3.0", null)
        ],
        Hashes = [new() { HashOrdinal = 0, FileOrdinal = 0, PackageOrdinal = 1, Kind = DependencyHashKind.NpmIntegrity, Algorithm = DependencyHashAlgorithm.Sha512, Value = "sha512-AA==" }],
        Published = [new() { PackageOrdinal = 0, FileOrdinal = 0, Ecosystem = DependencyEcosystem.Npm, Name = "app", Source = PublishedPackageSource.ManifestName }]
    };

    private static DependencyPackage Installed(int ordinal, string name, string version, bool? direct) => new()
    {
        PackageOrdinal = ordinal, FileOrdinal = 0, Ecosystem = DependencyEcosystem.Npm, Name = name, Version = version, IsDirect = direct,
        ReferenceKind = DependencyReferenceKind.Version
    };

    private static DependencyRequirement Required(int ordinal, int from, string name, string constraint, int? resolved) => new()
    {
        RequirementOrdinal = ordinal, FileOrdinal = 0, FromPackageOrdinal = from, Ecosystem = DependencyEcosystem.Npm, Name = name, Constraint = constraint,
        ResolvedPackageOrdinal = resolved, Resolution = resolved is null ? null : DependencyResolution.LockfilePath,
        SourceKind = DependencySourceKind.Registry, ReferenceKind = DependencyReferenceKind.Range, Strength = DependencyStrength.Strict
    };

    internal static async Task<JobResult> RunAsync(ServingFixture f)
    {
        await using var db = Db(f);
        await using var job = await RunningJobAsync(f);
        var reader = new EngineArtifactReader(f.Control.Artifacts.Driver, f.Control.Artifacts.Options);
        return (await new DependencyProjectionExecutor(db, reader, f.Forge.Jobs.Operations).RunAsync(new() { RepositoryId = f.RepositoryId },
            job.Run, Ct)).Result!;
    }

    // The projection requests reconciliation leaves, as (tenant, repository).
    private static async Task<(Guid, string)[]> ReconcileAsync(ServingFixture f)
    {
        await using (var installation = f.Forge.Identity.SystemDb())
        await using (var job = await HoldAsync(f, null))
            Assert.Equal(JobResultKind.Completed, (await new DependencyReconciliationExecutor(installation, f.Forge.Jobs.Operations)
                .RunAsync(new(), job.Run, Ct)).Result!.Kind);
        return [.. (await RequestsAsync(f)).Where(x => !x.Running).Select(x => (Guid.Parse(x.Partition), x.SubjectId!))];
    }

    // The outstanding projection job of each repository; a repeated request merges into it and keeps its id.
    private static async Task<Dictionary<long, Guid>> RequestIdsAsync(ServingFixture f) =>
        (await RequestsAsync(f)).ToDictionary(x => long.Parse(x.SubjectId!), x => x.Id);

    // Fails the transaction with the given ordinal as it starts.
    private sealed class FailingTransaction(int ordinal) : DbTransactionInterceptor
    {
        private int _started;

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default) =>
            ++_started == ordinal ? throw new InvalidOperationException("Injected transaction failure.") : ValueTask.FromResult(result);
    }

    // Copies the fixture repository with its builds and checkpoint `count` times under the following repository ids; returns
    // the last id.
    private static async Task<long> CloneRepositoryAsync(ServingFixture f, int count)
    {
        await using var db = f.Forge.Identity.SystemDb();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO catalog.repositories OVERRIDING SYSTEM VALUE
            SELECT (jsonb_populate_record(NULL::catalog.repositories, to_jsonb(r) || jsonb_build_object('RepositoryId', r."RepositoryId" + g,
                'ExternalRepositoryId', r."ExternalRepositoryId" || '-' || g))).*
            FROM catalog.repositories r, generate_series(1, {count}) g WHERE r."RepositoryId" = {f.RepositoryId}
            """, Ct);
        // The build lease's generated settlement marker is left to its default.
#pragma warning disable EF1002 // The column lists come from the catalogue; the values are parameters.
        await db.Database.ExecuteSqlRawAsync($$"""
            INSERT INTO indexing.builds ({{await TableColumns.WritableAsync(db, "indexing.builds", cancellationToken: Ct)}})
            SELECT {{await TableColumns.WritableAsync(db, "indexing.builds", "c", Ct)}}
            FROM indexing.builds b, generate_series(1, {0}) g,
                LATERAL jsonb_populate_record(NULL::indexing.builds, to_jsonb(b) || jsonb_build_object('RepositoryId', b."RepositoryId" + g,
                    'BuildId', md5(b."BuildId"::text || g)::uuid)) c
            WHERE b."RepositoryId" = {1}
            """, [count, f.RepositoryId], Ct);
#pragma warning restore EF1002
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO intelligence.dependency_projections
            SELECT (jsonb_populate_record(NULL::intelligence.dependency_projections, to_jsonb(d) || jsonb_build_object('RepositoryId', d."RepositoryId" + g,
                'DesiredBuildId', md5(d."DesiredBuildId"::text || g)::uuid))).*
            FROM intelligence.dependency_projections d, generate_series(1, {count}) g WHERE d."RepositoryId" = {f.RepositoryId}
            """, Ct);
        await transaction.CommitAsync(Ct);
        return f.RepositoryId + count;
    }

    private static async Task SetTenantStateAsync(ServingFixture f, TenantState state)
    {
        await using var db = f.Forge.Identity.TenantDb();
        (await db.Tenants.SingleAsync(Ct)).State = state;
        await db.SaveChangesAsync(Ct);
    }

    // Runs the intelligence subscriber's request operation for the fixture tenant.
    internal static async Task SubscribeAsync(ServingFixture f, RequestRepositoryProjection request)
    {
        await using var db = Db(f);
        Assert.True(await new RequestRepositoryProjectionHandler(db, f.Forge.Jobs.Operations).Handle(request, Ct));
    }

    internal static CorfedoDbContext Db(ServingFixture f, Guid? tenant = null) =>
        new(ProductDatabaseOptions.Create(f.Forge.Identity.Database.ConnectionString), new() { Kind = DatabaseAccessKind.System, TenantId = tenant ?? f.Tenant });

    // A running job attempt, in the tenant's partition when given, whose lease guards the handlers' writes; disposing it ends the attempt.
    internal static Task<JobHold> HoldAsync(ServingFixture f, Guid? tenant) => f.Forge.Jobs.HoldAsync(tenant, Ct);

    // A running attempt of a fixture tenant's job.
    internal static Task<JobHold> RunningJobAsync(ServingFixture f) => HoldAsync(f, f.Tenant);

    private static Task<IReadOnlyList<TestJob>> RequestsAsync(ServingFixture f) => f.Forge.Jobs.OutstandingAsync(DependencyProjection.Definition, Ct);

    private static readonly JobDefinition[] FollowUpDefinitions = [VulnerabilityAnalysis.Definition, PackageDirectoryRollup.Definition];

    // Scheduled vulnerability analysis and package directory requests, as (definition, subject) in definition order.
    private static async Task<(string, string)[]> FollowUpsAsync(ServingFixture f)
    {
        var rows = new List<(string, string)>();
        foreach (var definition in FollowUpDefinitions)
            rows.AddRange((await f.Forge.Jobs.OutstandingAsync(definition, Ct)).Where(x => !x.Running).Select(x => (definition.Key, x.SubjectId!)));
        return [.. rows.OrderBy(x => x.Item1, StringComparer.Ordinal)];
    }

    private static async Task DeleteFollowUpsAsync(ServingFixture f)
    {
        foreach (var definition in FollowUpDefinitions) await f.Forge.Jobs.ClearAsync(definition, Ct);
    }

    private static Task DeleteRequestsAsync(ServingFixture f) => f.Forge.Jobs.ClearAsync(DependencyProjection.Definition, Ct);

    private static Task<IReadOnlyList<TestJob>> CleanupRequestsAsync(ServingFixture f) => f.Forge.Jobs.OutstandingAsync(DependencyCleanup.TenantDefinition, Ct);
}
