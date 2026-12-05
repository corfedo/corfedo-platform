using Corfedo.Testing.Postgres;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Repositories;
using Microsoft.EntityFrameworkCore;
using Corfedo.Testing.Application.Execution;

namespace Corfedo.Features.Tests.Indexing.Requests;

[Trait("Category", "Integration")]
public sealed class BuildRequestTests
{
    private static Task<RequestIndexBuildRequest> SeedAsync(ForgeTestFixture fixture) => fixture.CreateBuildRequestAsync();

    // A build captures the workspace's effective masking and the platform policy with their hashes and the policy revision; the claim policy
    // sends the captured values.
    [Fact]
    public async Task Builds_capture_the_workspace_inputs_and_platform_policy()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var request = await SeedAsync(fixture);
        await using var db = fixture.Identity.TenantDb();
        db.TenantSettings.Add(new() { TenantId = fixture.Identity.Tenant, MaskCredentials = false });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await fixture.Gateway(false).InvokeAsync(request, fixture.Identity.Authority, TestContext.Current.CancellationToken);
        var build = await db.IndexBuilds.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        var captured = build.CapturedSettings;
        Assert.False(captured.MaskCredentials); Assert.Equal(BuildInputs.Policy.MaxDependencyFileBytes, captured.MaxDependencyFileBytes);
        Assert.Equal(BuildInputs.Workspace(false, new()).Hash, build.WorkspaceInputsHash); Assert.Equal(BuildInputs.PolicyHash, build.PolicyHash);
        Assert.Equal(BuildInputs.PolicyRevision, build.PolicyRevision);
        Assert.Equal(Corfedo.Features.Engine.EngineCompatibility.BuildArtifactFormat, build.ArtifactFormat); Assert.Equal("corfedo/repo42", build.RepositoryName);
        Assert.Equal((32 * 1024, 20_000, 30, 30), (captured.DenseMinFileBytes, captured.DenseLongLineBytes, captured.DenseLongLinePercent, captured.DenseEncodedPercent));
        Assert.NotEqual(BuildInputs.PolicyHash, BuildInputs.HashPolicy(BuildInputs.Policy with { DenseEncodedPercent = 0 }));
        Assert.NotEqual(BuildInputs.PolicyHash, BuildInputs.HashPolicy(BuildInputs.Policy with { DenseLongLinePercent = 0 }));
        var sent = Corfedo.Features.Indexing.Claims.BuildClaims.Policy(captured);
        Assert.False(sent.MaskCredentials);
        Assert.Equal((32UL * 1024, 20_000UL, 30U, 30U), (sent.DenseMinFileBytes, sent.DenseLongLineBytes, sent.DenseLongLinePercent, sent.DenseEncodedPercent));
        var policy = Corfedo.Features.Indexing.Claims.BuildClaims.Policy(new CapturedIndexingSettings { MaxDependencyFileBytes = 1024 });
        Assert.True(policy.MaskCredentials); Assert.Equal(1024UL, policy.MaxDependencyFileBytes);
        Assert.Equal((0UL, 0UL, 0U, 0U), (policy.DenseMinFileBytes, policy.DenseLongLineBytes, policy.DenseLongLinePercent, policy.DenseEncodedPercent));
    }

    // Build requests freeze the resolved commit and settings; idempotent retries return that same intent without another provider call.
    [Fact]
    public async Task Build_intent_captures_exact_commit_and_settings_and_retries_without_provider_work()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true); var request = await SeedAsync(fixture); var gateway = fixture.Gateway(false);
        var build = (await gateway.InvokeAsync(request, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Build;
        Assert.Equal(fixture.Commit, build.PinnedCommit); Assert.Equal(1, build.Generation); Assert.Equal(BuildStatus.Pending, build.Status);
        Assert.Equal("HEAD", fixture.ResolvedSelector);
        var calls = fixture.ProviderCalls; fixture.Commit = new('b', 40);
        Assert.Equal(build, (await gateway.InvokeAsync(request, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Build); Assert.Equal(calls, fixture.ProviderCalls);
        Assert.Equal(build, (await gateway.InvokeAsync(new GetIndexBuildRequest { RepositoryId = request.RepositoryId, BuildId = build.BuildId }, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Build);
        var changed = (await gateway.InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = request.RepositoryId, ExpectedRevision = 1,
            RefSelector = "refs/heads/feature/work", Settings = new() { MaxFileBytes = 4096, MaxPartitionBytes = 8192 } }, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Configuration;
        await using var db = fixture.Identity.TenantDb(); var captured = await db.IndexBuilds.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        // The build captures the platform's default patterns; the repository keeps only its overrides.
        Assert.Equal(BuildInputs.Policy.BaseExcludes, captured.CapturedSettings.BaseExcludes);
        Assert.Equal(BuildInputs.Policy.StoredPatterns, captured.CapturedSettings.StoredPatterns);
        Assert.Contains("**/.git/**", captured.CapturedSettings.BaseExcludes); Assert.Contains("**/*.tfstate", captured.CapturedSettings.BaseExcludes);
        Assert.Contains("**/yarn.lock", captured.CapturedSettings.StoredPatterns); Assert.DoesNotContain("**/*.har", captured.CapturedSettings.StoredPatterns);
        Assert.Equal(8 * 1024 * 1024, captured.CapturedSettings.MaxFileBytes);
        Assert.Equal(build.SettingsHash, Convert.ToHexStringLower(captured.SettingsHash));
        Assert.Equal(1, (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).DesiredGeneration);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request with { ExpectedConfigurationRevision = 2 }, fixture.Identity.Authority, TestContext.Current.CancellationToken))).Code);
        fixture.Commit = build.PinnedCommit;
        var rebuilt = (await gateway.InvokeAsync(request with { ExpectedConfigurationRevision = changed.Revision, IdempotencyKey = Guid.NewGuid() }, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Build;
        Assert.Equal(2, rebuilt.Generation); Assert.NotEqual(build.BuildId, rebuilt.BuildId); Assert.Equal(build.PinnedCommit, rebuilt.PinnedCommit);
        Assert.NotEqual(build.SettingsHash, rebuilt.SettingsHash); Assert.Contains("heads", fixture.ResolvedSelector!);
        Assert.Equal(BuildStatus.Superseded, ((await gateway.InvokeAsync(new GetIndexBuildRequest { RepositoryId = request.RepositoryId, BuildId = build.BuildId }, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Build).Status);
        Assert.All(fixture.Observation.ConnectionsDuringProviderCall, x => Assert.Equal(0, x));
        Assert.Equal(2, await db.AuditEvents.CountAsync(x => x.Action == "indexing.build.requested", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("configuration")] [InlineData("connection")] [InlineData("grant")] [InlineData("delete")] [InlineData("disable")]
    public async Task Changed_authority_during_ref_resolution_prevents_build_and_generation_commit(string change)
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true); var input = await SeedAsync(fixture);
        fixture.DuringRevisionCall = async () =>
        {
            await using var db = fixture.Identity.TenantDb();
            switch (change)
            {
                case "configuration": (await db.RepositoryIndexConfigurations.SingleAsync()).Revision++; break;
                case "connection": (await db.ForgeConnections.SingleAsync()).Revision++; break;
                case "grant": (await db.Memberships.SingleAsync(x => x.ActorId == fixture.Identity.Actor)).State = MembershipState.Suspended; break;
                case "delete": (await db.Repositories.SingleAsync()).Lifecycle = RepositoryLifecycle.Deleting; break;
                case "disable": (await db.Repositories.SingleAsync()).IndexingEnabled = false; break;
            }
            await db.SaveChangesAsync();
        };
        var error = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Gateway(true).InvokeAsync(input, fixture.Identity.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(change switch { "grant" or "delete" => FailureCode.PermissionDenied, "configuration" => FailureCode.RevisionChanged, _ => FailureCode.Conflict }, error.Code);
        await using var check = fixture.Identity.TenantDb(); Assert.Empty(await check.IndexBuilds.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, (await check.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).DesiredGeneration);
        Assert.False(await check.AuditEvents.AnyAsync(x => x.Action == "indexing.build.requested", cancellationToken: TestContext.Current.CancellationToken));
        Assert.All(fixture.Observation.ConnectionsDuringProviderCall, x => Assert.Equal(0, x));
    }

    [Fact]
    public async Task Concurrent_duplicate_requests_have_one_generation_and_one_durable_intent()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var request = await SeedAsync(fixture);
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var count = 0;
        fixture.DuringRevisionCall = async () => { if (Interlocked.Increment(ref count) == 2) barrier.TrySetResult(); await barrier.Task.WaitAsync(TimeSpan.FromSeconds(15)); };
        var results = await Task.WhenAll(fixture.Gateway(false).InvokeAsync(request, fixture.Identity.Authority, TestContext.Current.CancellationToken).AsTask(),
            fixture.Gateway(true).InvokeAsync(request, fixture.Identity.Authority, TestContext.Current.CancellationToken).AsTask());
        Assert.Equal(results[0], results[1]);
        await using var db = fixture.Identity.TenantDb(); Assert.Single(await db.IndexBuilds.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).DesiredGeneration);
        Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.build.requested").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // A new request while the current build is still pending at the same inputs returns that build instead of restarting it; a new commit
    // supersedes it.
    [Fact]
    public async Task Repeated_requests_at_the_same_inputs_return_the_pending_build()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var request = await SeedAsync(fixture); var gateway = fixture.Gateway(false);
        var build = (await gateway.InvokeAsync(request, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Build;
        Assert.Equal(build, (await gateway.InvokeAsync(request with { IdempotencyKey = Guid.NewGuid() }, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Build);
        await using var db = fixture.Identity.TenantDb();
        Assert.Equal((1, 1), (await db.IndexBuilds.CountAsync(TestContext.Current.CancellationToken),
            await db.AuditEvents.CountAsync(x => x.Action == "indexing.build.requested", TestContext.Current.CancellationToken)));
        fixture.Commit = new('b', 40);
        var newer = (await gateway.InvokeAsync(request with { IdempotencyKey = Guid.NewGuid() }, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Build;
        Assert.Equal((2, fixture.Commit), (newer.Generation, newer.PinnedCommit));
        Assert.Equal(IndexBuildState.Superseded, (await db.IndexBuilds.AsNoTracking().SingleAsync(x => x.BuildId == build.BuildId, TestContext.Current.CancellationToken)).State);
    }

    // A build pending at a newer output revision, requested by a newer release during a rolling update, answers a request at the same
    // commit and inputs.
    [Fact]
    public async Task A_pending_build_at_a_newer_output_revision_answers_the_request()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var request = await SeedAsync(fixture); var gateway = fixture.Gateway(false);
        var build = (await gateway.InvokeAsync(request, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Build;
        await using var db = fixture.Identity.TenantDb();
        await db.IndexBuilds.Where(x => x.BuildId == build.BuildId).ExecuteUpdateAsync(x => x.SetProperty(b => b.OutputRevision,
            Corfedo.Features.Engine.EngineCompatibility.OutputRevision + 1), TestContext.Current.CancellationToken);
        Assert.Equal(build.BuildId, (await gateway.InvokeAsync(request with { IdempotencyKey = Guid.NewGuid() }, fixture.Identity.Authority,
            TestContext.Current.CancellationToken)).Build.BuildId);
        Assert.Equal(1, await db.IndexBuilds.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task New_intent_supersession_generation_and_required_audit_roll_back_together()
    {
        var inject = false;
        var fault = new RollbackAfterSave(async (db, ct) =>
        {
            Assert.Equal(2, await db.IndexBuilds.CountAsync(ct)); Assert.Equal(2, (await db.Repositories.SingleAsync(ct)).DesiredGeneration);
            Assert.Equal(1, await db.IndexBuilds.CountAsync(x => x.State == IndexBuildState.Superseded, ct));
            Assert.Equal(2, await db.AuditEvents.CountAsync(x => x.Action == "indexing.build.requested", ct));
        }, _ => inject);
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, fault); var input = await SeedAsync(fixture);
        await fixture.Gateway(false).InvokeAsync(input, fixture.Identity.Authority, TestContext.Current.CancellationToken); inject = true; fixture.Commit = new('b', 40);
        await InvocationFailures.InternalAsync<InjectedCommitFailure>(async () => await fixture.Gateway(false).InvokeAsync(input with { IdempotencyKey = Guid.NewGuid() }, fixture.Identity.Authority, TestContext.Current.CancellationToken));
        Assert.True(fault.Observed); await using var check = fixture.Identity.TenantDb();
        Assert.Equal(IndexBuildState.Pending, (await check.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal(1, (await check.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).DesiredGeneration);
        Assert.Single(await check.AuditEvents.Where(x => x.Action == "indexing.build.requested").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("commit")] [InlineData("settings")] [InlineData("patterns")] [InlineData("hash")]
    public async Task Captured_inputs_cannot_be_modified_through_tracked_saves(string field)
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var input = await SeedAsync(fixture);
        await fixture.Gateway(false).InvokeAsync(input, fixture.Identity.Authority, TestContext.Current.CancellationToken);
        await using var db = fixture.Identity.TenantDb(); var build = await db.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        switch (field)
        {
            case "commit": build.PinnedCommit = new('c', 40); break;
            case "settings": build.CapturedSettings.DependenciesEnabled = false; break;
            case "patterns": build.CapturedSettings.BaseExcludes[0] = "other/**"; break;
            case "hash": build.WorkspaceInputsHash[0] ^= 255; break;
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    // A rename the forge reports when the build is requested is recorded on the repository, and the build captures the new name.
    [Fact]
    public async Task A_build_captures_the_name_the_forge_reports()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var request = await SeedAsync(fixture);
        fixture.BuildRepository = ForgeTestFixture.Repository(42, "corfedo/renamed");
        await fixture.Gateway(false).InvokeAsync(request, fixture.Identity.Authority, TestContext.Current.CancellationToken);
        await using var db = fixture.Identity.TenantDb();
        Assert.Equal("corfedo/renamed", (await db.Repositories.SingleAsync(TestContext.Current.CancellationToken)).CurrentName);
        Assert.Equal("corfedo/renamed", (await db.IndexBuilds.SingleAsync(TestContext.Current.CancellationToken)).RepositoryName);
    }

    // A build in progress under the repository's earlier name does not answer a request that resolves the same commit under a new name: the
    // request records the rename and supersedes it.
    [Fact]
    public async Task A_rename_at_the_same_commit_replaces_the_build_in_progress()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var request = await SeedAsync(fixture); var gateway = fixture.Gateway(false);
        var build = (await gateway.InvokeAsync(request, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Build;
        fixture.BuildRepository = ForgeTestFixture.Repository(42, "corfedo/renamed");
        var renamed = (await gateway.InvokeAsync(request with { IdempotencyKey = Guid.NewGuid() }, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Build;
        Assert.NotEqual(build.BuildId, renamed.BuildId); Assert.Equal((2, build.PinnedCommit), (renamed.Generation, renamed.PinnedCommit));
        await using var db = fixture.Identity.TenantDb();
        Assert.Equal("corfedo/renamed", (await db.Repositories.SingleAsync(TestContext.Current.CancellationToken)).CurrentName);
        Assert.Equal("corfedo/renamed", (await db.IndexBuilds.AsNoTracking().SingleAsync(x => x.BuildId == renamed.BuildId, TestContext.Current.CancellationToken)).RepositoryName);
        Assert.Equal(IndexBuildState.Superseded, (await db.IndexBuilds.AsNoTracking().SingleAsync(x => x.BuildId == build.BuildId, TestContext.Current.CancellationToken)).State);
    }

    [Theory]
    [InlineData("invalid-sha")] [InlineData("different-sha")] [InlineData("rename")]
    public async Task Invalid_or_changed_provider_resolution_cannot_create_intent(string change)
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var request = await SeedAsync(fixture);
        if (change == "different-sha")
        {
            await fixture.Gateway(false).InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = request.RepositoryId, ExpectedRevision = 1,
                RefSelector = new('b', 40), Settings = new() }, fixture.Identity.Authority, TestContext.Current.CancellationToken);
            request = request with { ExpectedConfigurationRevision = 2 };
        }
        if (change == "invalid-sha") fixture.Commit = "provider-secret-not-a-commit";
        if (change == "rename") fixture.DuringRevisionCall = () => { fixture.BuildRepository = ForgeTestFixture.Repository(42, "corfedo/renamed"); return Task.CompletedTask; };
        var error = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Gateway(true).InvokeAsync(request, fixture.Identity.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(change == "rename" ? FailureCode.Conflict : FailureCode.Unavailable, error.Code); Assert.DoesNotContain("provider-secret", error.ToString());
        await using var db = fixture.Identity.TenantDb(); Assert.Empty(await db.IndexBuilds.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Read_grants_admit_build_reads_but_cannot_request_new_builds_or_read_another_repository()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var input = await SeedAsync(fixture);
        var build = (await fixture.Gateway(false).InvokeAsync(input, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Build;
        await using (var db = fixture.Identity.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == fixture.Identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Member;
            db.RepositoryActorGrants.Add(new() { TenantId = fixture.Identity.Tenant, RepositoryId = input.RepositoryId, ActorId = fixture.Identity.Actor });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var calls = fixture.ProviderCalls;
        Assert.Equal(build, (await fixture.Gateway(true).InvokeAsync(new GetIndexBuildRequest { RepositoryId = input.RepositoryId, BuildId = build.BuildId }, fixture.Identity.Authority, TestContext.Current.CancellationToken)).Build);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Gateway(true).InvokeAsync(input, fixture.Identity.Authority, TestContext.Current.CancellationToken))).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Gateway(true).InvokeAsync(new GetIndexBuildRequest()
            { RepositoryId = input.RepositoryId + 1, BuildId = build.BuildId }, fixture.Identity.Authority, TestContext.Current.CancellationToken))).Code);
        Assert.Equal(calls, fixture.ProviderCalls);
    }
}
