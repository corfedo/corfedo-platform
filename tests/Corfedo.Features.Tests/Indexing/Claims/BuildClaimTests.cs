using BuildAssignment = Corfedo.Engine.Protocol.V1.BuildAssignment;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Identity;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Security;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Corfedo.Features.Engine;
using Corfedo.Work;
using Corfedo.Features.Indexing.Claims;

namespace Corfedo.Features.Tests.Indexing.Claims;

[Collection("Indexing admission")]
[Trait("Category", "Integration")]
public sealed class BuildClaimTests
{
    private static Task<EngineControlFixture> ControlAsync(ForgeTestFixture forge, RollbackAfterSave? fault = null) => EngineControlFixture.CreateAsync(TestOperations.Operations,
        fault, forge.Identity, forge.ConfigureControl, forge.ControlRuntime, observed: forge.ControlObserved, files: forge.ControlFiles);
    private static ClaimBuildsRequest Claim(RegisterNodeRequest registration) => new() { Node = registration.Node, AvailableSlots = registration.Indexer.Slots };
    private static AttemptAuthority Authority(RegisterNodeRequest registration, BuildAssignment assignment) => new()
        { Node = registration.Node, Build = assignment.Content.Build };

    // Concurrent first claims of a workspace create one fingerprint key in a tenant envelope; later claims read it.
    [Fact]
    public async Task Concurrent_first_claims_create_one_workspace_fingerprint_key()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var control = await ControlAsync(forge);
        var encryption = control.Services.GetRequiredService<SecretEncryption>();
        async Task<byte[]> ClaimKeyAsync()
        {
            await using var db = forge.Identity.TenantDb();
            await using var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            var key = await BuildClaims.FingerprintKeyAsync(db, new SecretStorage(db, encryption), forge.Identity.Tenant, TestContext.Current.CancellationToken);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken); await transaction.CommitAsync(TestContext.Current.CancellationToken);
            return key;
        }
        var keys = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ClaimKeyAsync()));
        Assert.All(keys, x => { Assert.Equal(32, x.Length); Assert.Equal(keys[0], x); });
        Assert.Equal(keys[0], await ClaimKeyAsync());
        await using var check = forge.Identity.TenantDb();
        var row = Assert.Single(await check.CredentialFingerprintKeys.ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal(BuildClaims.FingerprintKeyPurpose,
            (await check.SecretEnvelopes.SingleAsync(x => x.SecretId == row.SecretId, TestContext.Current.CancellationToken)).Purpose);
    }

    [Fact]
    public async Task Claims_capture_settings_exact_commit_credentials_and_attempt_authority_and_renew_after_platform_restart()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true); var input = await forge.CreateBuildRequestAsync();
        var build = (await forge.Gateway(false).InvokeAsync(input, forge.Identity.Authority, TestContext.Current.CancellationToken)).Build;
        await using var control = await ControlAsync(forge); var registration = EngineControlFixture.Registration();
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        var assignment = Assert.Single((await client.ClaimBuildsAsync(Claim(registration), control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments);
        Assert.Equal(EngineGuid.ToBytes(build.BuildId), assignment.Content.Build.BuildId); Assert.Equal(forge.Commit, assignment.Content.SourceRevision);
        Assert.Equal((ulong)input.RepositoryId, assignment.Content.RepositoryId); Assert.Equal(EngineGuid.ToBytes(forge.Identity.Tenant), assignment.Content.TenantId);
        Assert.Equal(1U, assignment.Content.Build.Attempt); Assert.Equal("ghs_scoped", assignment.CloneConfiguration.Credential.HttpBasic.Password);
        Assert.Equal("x-access-token", assignment.CloneConfiguration.Credential.HttpBasic.Username); Assert.NotNull(assignment.CloneConfiguration.Credential.ExpiresAt);
        Assert.Contains("**/.git/**", assignment.Policy.BaseExcludes); Assert.True(assignment.Policy.MaskCredentials);
        Assert.Equal("corfedo/repo42", assignment.RepositoryName);
        Assert.Equal(32, assignment.CredentialFingerprintKey.Length);
        Assert.DoesNotContain("ghs_", assignment.CloneConfiguration.Url); Assert.StartsWith("attempts/", assignment.OutputKeyPrefix);
        Assert.Empty((await client.ClaimBuildsAsync(Claim(registration), control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments);
        var updated = (await forge.Gateway(false).InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = input.RepositoryId, ExpectedRevision = 1,
            RefSelector = "HEAD", Settings = new() { MaxFileBytes = 4096, MaxPartitionBytes = 4096 } }, forge.Identity.Authority, TestContext.Current.CancellationToken)).Configuration;
        Assert.Equal(2, updated.Revision); Assert.Equal(8UL * 1024 * 1024, assignment.Policy.MaxFileBytes); Assert.Equal(8UL * 1024 * 1024, assignment.Policy.MaxDependencyFileBytes);
        await control.RestartAsync(); control.Clock.Advance(TimeSpan.FromSeconds(10));
        client = new(control.Channel);
        var renewed = await client.RenewBuildLeaseAsync(new() { Authority = Authority(registration, assignment) }, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(LeaseDecision.Accepted, renewed.Decision); Assert.True(renewed.ExpiresAt > assignment.Lease.ExpiresAt);
        var progress = new ReportBuildProgressRequest { Authority = Authority(registration, assignment), Sequence = 2,
            Progress = new() { Phase = BuildPhase.Indexing, FilesProcessed = 10, BytesProcessed = 100 } };
        Assert.Equal(LeaseDecision.Accepted, (await client.ReportBuildProgressAsync(progress, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        Assert.Equal(LeaseDecision.Accepted, (await client.ReportBuildProgressAsync(progress, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        var stale = progress.Clone(); stale.Sequence = 1; stale.Progress.FilesProcessed = 1;
        Assert.Equal(LeaseDecision.Accepted, (await client.ReportBuildProgressAsync(stale, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        var conflict = progress.Clone(); conflict.Progress.FilesProcessed++;
        await Assert.ThrowsAsync<RpcException>(async () => await client.ReportBuildProgressAsync(conflict, control.Headers(), cancellationToken: TestContext.Current.CancellationToken));
        await using var db = forge.Identity.TenantDb(); var attempt = await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(10, attempt.FilesProcessed); Assert.Equal(2, attempt.ProgressSequence);
        // The build holds the indexer incarnation's lease at the attempt's epoch; the token the engine carries is that fence, never a stored secret.
        var held = await db.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(IndexBuildState.Running, held.State); Assert.Equal(attempt.AttemptNumber, held.CurrentAttemptNumber);
        var lease = await BuildLeaseRecords.ReadAsync(control, held.BuildId, TestContext.Current.CancellationToken);
        Assert.Equal((new OwnerId(EngineGuid.FromBytes(registration.Node.Incarnation)), (long)attempt.AttemptNumber), (lease.Owner, lease.Epoch));
        Assert.Equal(renewed.ExpiresAt.ToDateTimeOffset(), lease.ExpiresAt!.Value, TimeSpan.FromMinutes(1));
        Assert.All(forge.Observation.ConnectionsDuringProviderCall, count => Assert.Equal(0, count));
    }

    [Fact]
    public async Task Competing_claims_create_one_attempt_and_respect_worker_capacity()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        forge.Pages[1] = new() { HasMore = false, Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(43)] };
        var rule = await forge.CreateRuleAsync();
        await forge.DiscoverAsync(rule);
        var repositories = (await forge.Gateway(false).InvokeAsync(new ListRepositoriesRequest(), forge.Identity.Authority, TestContext.Current.CancellationToken)).Repositories;
        var input = new RequestIndexBuildRequest { RepositoryId = repositories.Single(x => x.Name == "forge.example/corfedo/repo42").RepositoryId,
            ExpectedConfigurationRevision = 1, IdempotencyKey = Guid.NewGuid() };
        await forge.Gateway(false).InvokeAsync(input, forge.Identity.Authority, TestContext.Current.CancellationToken);
        await using var control = await ControlAsync(forge); var registration = EngineControlFixture.Registration(); registration.Indexer.Slots = 1;
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: TestContext.Current.CancellationToken); var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        var calls = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.ClaimBuildsAsync(Claim(registration), control.Headers()).ResponseAsync));
        Assert.Single(calls.SelectMany(x => x.Assignments));
        forge.BuildRepository = ForgeTestFixture.Repository(43);
        await forge.Gateway(false).InvokeAsync(input with { RepositoryId = repositories.Single(x => x.Name == "forge.example/corfedo/repo43").RepositoryId,
            IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority, TestContext.Current.CancellationToken);
        Assert.Empty((await client.ClaimBuildsAsync(Claim(registration), control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments);
        await using var db = forge.Identity.TenantDb(); Assert.Single(await db.IndexBuildAttempts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.attempt.claimed").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // Changes while credentials are minted must prevent assignment, revoke the unused reservation and release every charge.
    [Theory]
    [InlineData("connection")] [InlineData("delete")] [InlineData("disable")] [InlineData("generation")] [InlineData("incarnation")] [InlineData("tenant")]
    public async Task Authority_changes_during_external_clone_issuance_prevent_claim(string change)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true); var input = await forge.CreateBuildRequestAsync();
        await forge.Gateway(false).InvokeAsync(input, forge.Identity.Authority, TestContext.Current.CancellationToken);
        await using var control = await ControlAsync(forge); var registration = EngineControlFixture.Registration();
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var changed = false;
        forge.DuringProviderCall = async () =>
        {
            if (changed) return; changed = true;
            await using var db = forge.Identity.TenantDb();
            switch (change)
            {
                case "connection": (await db.ForgeConnections.SingleAsync()).Revision++; break;
                case "delete": (await db.Repositories.SingleAsync()).Lifecycle = RepositoryLifecycle.Deleting; break;
                case "tenant": (await db.Tenants.SingleAsync()).State = TenantState.Suspended; break;
                case "disable": (await db.Repositories.SingleAsync()).IndexingEnabled = false; break;
                case "generation": (await db.Repositories.SingleAsync()).DesiredGeneration++; break;
                case "incarnation": var next = registration.Clone(); next.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid()); await control.Client.RegisterNodeAsync(next, control.Headers()); break;
            }
            await db.SaveChangesAsync();
        };
        Assert.Empty((await new BuildCoordinator.BuildCoordinatorClient(control.Channel).ClaimBuildsAsync(Claim(registration), control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments);
        await using var check = forge.Identity.TenantDb(); var attempt = await check.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(IndexAttemptState.Revoked, attempt.State); Assert.Null(attempt.AssignedAt); Assert.False(attempt.CompletionCapacityHeld);
        Assert.Equal(0, attempt.StorageChargeBytes);
        Assert.Equal(0, (await check.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outstanding);
        Assert.Empty(await check.AuditEvents.Where(x => x.Action == "indexing.attempt.claimed").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.All(forge.Observation.ConnectionsDuringProviderCall, count => Assert.Equal(0, count));
    }

    [Fact]
    public async Task Expired_leases_settle_once_and_retry_with_a_new_namespace_up_to_the_attempt_limit()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); var input = await forge.CreateBuildRequestAsync();
        await forge.Gateway(false).InvokeAsync(input, forge.Identity.Authority, TestContext.Current.CancellationToken);
        await using var control = await ControlAsync(forge); var registration = EngineControlFixture.Registration();
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: TestContext.Current.CancellationToken); var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        var namespaces = new HashSet<string>();
        for (var number = 1; number <= 3; number++)
        {
            var assignment = Assert.Single((await client.ClaimBuildsAsync(Claim(registration), control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments);
            Assert.Equal((uint)number, assignment.Content.Build.Attempt); Assert.True(namespaces.Add(assignment.OutputKeyPrefix));
            await BuildLeaseRecords.ExpireAsync(control, TestContext.Current.CancellationToken);
            Assert.Equal(LeaseDecision.Fenced, (await client.RenewBuildLeaseAsync(new() { Authority = Authority(registration, assignment) }, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
            await control.Client.HeartbeatAsync(new() { Node = registration.Node, Sequence = (ulong)number }, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        }
        Assert.Empty((await client.ClaimBuildsAsync(Claim(registration), control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments);
        await using var check = forge.Identity.TenantDb(); Assert.Equal(IndexBuildState.Failed, (await check.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal(3, await check.IndexBuildAttempts.CountAsync(x => x.State == IndexAttemptState.Expired, TestContext.Current.CancellationToken));
        Assert.Equal(3, await check.AuditEvents.CountAsync(x => x.Action == "indexing.attempt.expired", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("attempt")] [InlineData("incarnation")] [InlineData("disable")] [InlineData("delete")] [InlineData("generation")] [InlineData("tenant")]
    public async Task Lease_and_progress_reject_stale_authority(string change)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); var input = await forge.CreateBuildRequestAsync();
        await forge.Gateway(false).InvokeAsync(input, forge.Identity.Authority, TestContext.Current.CancellationToken);
        await using var control = await ControlAsync(forge); var registration = EngineControlFixture.Registration();
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: TestContext.Current.CancellationToken); var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        var assignment = Assert.Single((await client.ClaimBuildsAsync(Claim(registration), control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments); var authority = Authority(registration, assignment);
        await using (var db = forge.Identity.TenantDb())
        {
            switch (change)
            {
                case "attempt": authority.Build.Attempt++; break;
                case "incarnation": var next = registration.Clone(); next.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid()); await control.Client.RegisterNodeAsync(next, control.Headers(), cancellationToken: TestContext.Current.CancellationToken); break;
                case "tenant": (await db.Tenants.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State = TenantState.Suspended; break;
                case "disable": (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).IndexingEnabled = false; break;
                case "delete": (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Lifecycle = RepositoryLifecycle.Deleting; break;
                case "generation": (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).DesiredGeneration++; break;
            }
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var expected = change is "attempt" or "incarnation" ? LeaseDecision.Fenced : LeaseDecision.Revoked;
        Assert.Equal(expected, (await client.RenewBuildLeaseAsync(new() { Authority = authority }, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        Assert.Equal(expected, (await client.ReportBuildProgressAsync(new() { Authority = authority, Sequence = 1, Progress = new() { Phase = BuildPhase.Fetching } }, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
    }

    // A failed reservation commit must leave no attempt, audit or consumed attempt number and keep the build pending.
    [Fact]
    public async Task Claim_attempt_build_and_audit_rollback_together()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); var input = await forge.CreateBuildRequestAsync();
        await forge.Gateway(false).InvokeAsync(input, forge.Identity.Authority, TestContext.Current.CancellationToken);
        var fault = new RollbackAfterSave(async (db, ct) =>
        { Assert.Single(await db.IndexBuildAttempts.ToArrayAsync(ct)); Assert.Equal(IndexBuildState.Running, (await db.IndexBuilds.SingleAsync(ct)).State); },
            db => db.ChangeTracker.Entries<IndexBuildAttempt>().Any());
        await using var control = await ControlAsync(forge, fault); var registration = EngineControlFixture.Registration();
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InjectedCommitFailure>(async () => await control.Destination.InvokeSystemAsync(new ClaimEngineBuild { Caller = EngineControlFixture.Caller(), Input = Claim(registration) }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.True(fault.Observed);
        await using var check = forge.Identity.TenantDb(); Assert.Empty(await check.IndexBuildAttempts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(IndexBuildState.Pending, (await check.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State); Assert.Equal(0, (await check.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).CurrentAttemptNumber);
        Assert.Empty(await check.AuditEvents.Where(x => x.Action == "indexing.attempt.claimed").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // A forge refusal consumes only its fenced reservation attempt, releases unused bytes and delays retries; the next attempt can assign. A
    // rename the claim observes is recorded on the repository, and the assignment sends the name the build captured.
    [Fact]
    public async Task Forge_failures_release_unused_reservations_and_leave_bounded_delayed_intent()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); var input = await forge.CreateBuildRequestAsync();
        await forge.Gateway(false).InvokeAsync(input, forge.Identity.Authority, TestContext.Current.CancellationToken);
        await using var control = await ControlAsync(forge); var registration = EngineControlFixture.Registration();
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: TestContext.Current.CancellationToken); var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        forge.ProviderStatus = 403;
        Assert.Empty((await client.ClaimBuildsAsync(Claim(registration), control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments);
        var calls = forge.ProviderCalls;
        Assert.Empty((await client.ClaimBuildsAsync(Claim(registration), control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments); Assert.Equal(calls, forge.ProviderCalls);
        await using (var db = forge.Identity.TenantDb())
        {
            var build = await db.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); Assert.Equal(IndexBuildState.Pending, build.State);
            Assert.NotNull(build.DueAt); Assert.Equal(1, build.CurrentAttemptNumber);
            var attempt = await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); Assert.Null(attempt.AssignedAt); Assert.False(attempt.CompletionCapacityHeld);
            Assert.Equal(IndexAttemptState.Revoked, attempt.State); Assert.Equal(0, attempt.StorageChargeBytes);
        }
        // Age the build past its due time; advancing a Control host clock cannot change PostgreSQL authority.
        await BuildLeaseRecords.DueAsync(control, TestContext.Current.CancellationToken);
        forge.ProviderStatus = 201;
        await control.Client.HeartbeatAsync(new() { Node = registration.Node, Sequence = 1 }, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        forge.BuildRepository = ForgeTestFixture.Repository(42, "corfedo/renamed");
        var assignment = Assert.Single((await client.ClaimBuildsAsync(Claim(registration), control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments);
        Assert.Equal("corfedo/repo42", assignment.RepositoryName); Assert.Equal(forge.BuildRepository.CloneUrl, assignment.CloneConfiguration.Url);
        await using var check = forge.Identity.TenantDb();
        Assert.Equal("corfedo/renamed", (await check.Repositories.SingleAsync(TestContext.Current.CancellationToken)).CurrentName);
        Assert.Equal("corfedo/repo42", (await check.IndexBuilds.SingleAsync(TestContext.Current.CancellationToken)).RepositoryName);
    }

    // Attempt ownership must match both its canonical build and registered incarnation; each mismatch is rejected by a PostgreSQL FK.
    [Theory]
    [InlineData("tenant")] [InlineData("repository")] [InlineData("incarnation")]
    public async Task PostgreSQL_rejects_mismatched_attempt_ownership(string mismatch)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); var input = await forge.CreateBuildRequestAsync();
        var build = (await forge.Gateway(false).InvokeAsync(input, forge.Identity.Authority, TestContext.Current.CancellationToken)).Build;
        await using var control = await ControlAsync(forge); var registration = EngineControlFixture.Registration();
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        long otherRepository;
        await using (var db = forge.Identity.TenantDb())
        {
            var repository = new Repository { TenantId = forge.Identity.Tenant, ForgeOrigin = "https://forge.example", ExternalRepositoryId = "another", CurrentName = "org/another", CloneUrl = "https://forge.example/org/another.git" };
            db.Repositories.Add(repository); await db.SaveChangesAsync(TestContext.Current.CancellationToken); otherRepository = repository.RepositoryId;
        }
        await using var check = forge.Identity.SystemDb();
        check.IndexBuildAttempts.Add(new() { BuildId = build.BuildId, AttemptNumber = 1,
            TenantId = mismatch == "tenant" ? forge.Identity.OtherTenant : forge.Identity.Tenant,
            RepositoryId = mismatch == "repository" ? otherRepository : input.RepositoryId,
            WorkerId = registration.Node.NodeId, WorkerIncarnation = mismatch == "incarnation" ? Guid.NewGuid() : EngineGuid.FromBytes(registration.Node.Incarnation),
            CreatedAt = control.Clock.GetUtcNow(), AssignedAt = control.Clock.GetUtcNow(),
            CompletionCapacityHeld = true, MaximumOutputBytes = 1024, StorageChargeBytes = 1024,
            OutputBackend = "shared", OutputKeyPrefix = "attempts/test" });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => check.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    // An expired assigned attempt is settled by Control's Corfedo Work expiry settlement, leaving the build pending and due and the attempt
    // terminal without a manual call.
    [Fact]
    public async Task Control_settles_an_expired_lease_without_a_manual_call()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); var input = await forge.CreateBuildRequestAsync();
        await forge.Gateway(false).InvokeAsync(input, forge.Identity.Authority, TestContext.Current.CancellationToken);
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, runtime: forge.ControlRuntime, observed: forge.ControlObserved,
            configure: forge.ConfigureControl, files: forge.ControlFiles, recovery: true);
        var registration = EngineControlFixture.Registration(); await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single((await new BuildCoordinator.BuildCoordinatorClient(control.Channel).ClaimBuildsAsync(Claim(registration), control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments);
        // Ageing the lease past its expiry; the settlement still reads the real database clock.
        await BuildLeaseRecords.ExpireLeasesAsync(control, TestContext.Current.CancellationToken);
        await Eventual.UntilAsync(async () =>
        {
            await using var db = forge.Identity.TenantDb();
            return (await db.IndexBuilds.SingleAsync()).State == IndexBuildState.Pending && (await db.IndexBuildAttempts.SingleAsync()).State == IndexAttemptState.Expired
                && (await BuildLeaseRecords.ReadAsync(control)).DueAt is not null;
        }, "Control's lease expiry settlement", TimeSpan.FromSeconds(15));
    }

    // Claims accept an indexer of any engine release whose wire version and output format are supported, so builds requested
    // by one platform release are built by indexers of another.
    [Fact]
    public async Task An_indexer_of_another_engine_release_claims_the_build()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await forge.Gateway(false).InvokeAsync(await forge.CreateBuildRequestAsync(), forge.Identity.Authority, TestContext.Current.CancellationToken);
        await using var control = await ControlAsync(forge);
        var other = EngineControlFixture.Registration(); other.EngineRelease = "0.1.0-other.fixture";
        await control.Client.RegisterNodeAsync(other, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        Assert.Single((await client.ClaimBuildsAsync(Claim(other), control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments);
    }
}
