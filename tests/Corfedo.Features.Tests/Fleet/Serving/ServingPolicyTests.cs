using Corfedo.Features.Fleet;
using Corfedo.Features.Fleet.Publication;
using Corfedo.Features.Fleet.Serving;
using Corfedo.Runtime.Audit;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Features.Fleet.Reconciliation;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Work;
using Corfedo.Work.PostgreSql;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Fleet.Serving;

[Trait("Category", "Integration")]
public sealed class ServingPolicyTests
{
    // Raising replica policy must block one-copy cutover; lowering it can admit that same exact READY target without rebuilding it.
    [Fact]
    public async Task Publication_counts_complete_replicas_under_the_current_policy()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        await ConfigureAsync(f.Forge.Identity, new() { ExpectedRevision = 1, ReplicaCount = 2 });
        Assert.False(await f.PublishAsync(build));
        await ConfigureAsync(f.Forge.Identity, new() { ExpectedRevision = 2, ReplicaCount = 1 });
        Assert.True(await f.PublishAsync(build));
    }

    // Concurrent identical setup calls must commit one policy revision/audit, preserve approved defaults, and reject a stale differing edit.
    [Fact]
    public async Task Configuration_is_persisted_idempotent_and_revision_checked()
    {
        await using var f = await IdentityFixture.CreateAsync();
        await using (var db = f.SystemDb())
        {
            var policy = await db.ServingPolicies.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(1, policy.ReplicaCount); Assert.Equal(300, policy.RetentionSeconds);
        }
        var config = new ServingPolicyConfiguration { ExpectedRevision = 1, ReplicaCount = 3, RetentionSeconds = 3600 };
        var revisions = await Task.WhenAll(ConfigureAsync(f, config), ConfigureAsync(f, config));
        Assert.All(revisions, revision => Assert.Equal(2, revision));
        var failure = await Assert.ThrowsAsync<OperationFailure>(() => ConfigureAsync(f, config with { ReplicaCount = 2 }));
        Assert.Equal(FailureCode.RevisionChanged, failure.Code);
        await using var check = f.SystemDb();
        Assert.Single(await check.AuditEvents.Where(x => x.Action == "serving.policy.configured").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(3, (await check.ServingPolicies.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ReplicaCount);
        await using var tenant = f.TenantDb(); Assert.Empty(await tenant.ServingPolicies.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // A configuration without an expected revision declares the policy: an equal policy keeps its revision and audit, a different one is
    // the next revision at any current revision, and a configuration that names a stale revision is still refused.
    [Fact]
    public async Task Declared_policy_replaces_the_current_policy_at_any_revision()
    {
        await using var f = await IdentityFixture.CreateAsync();
        Assert.Equal(1, await ConfigureAsync(f, new()));
        Assert.Equal(2, await ConfigureAsync(f, new() { ReplicaCount = 2 }));
        Assert.Equal(2, await ConfigureAsync(f, new() { ReplicaCount = 2 }));
        Assert.Equal(3, await ConfigureAsync(f, new() { ReplicaCount = 3, RetentionSeconds = 60 }));
        var failure = await Assert.ThrowsAsync<OperationFailure>(() => ConfigureAsync(f, new() { ExpectedRevision = 2, ReplicaCount = 1 }));
        Assert.Equal(FailureCode.RevisionChanged, failure.Code);
        failure = await Assert.ThrowsAsync<OperationFailure>(() => ConfigureAsync(f, new() { ExpectedRevision = 0, ReplicaCount = 1 }));
        Assert.Equal(FailureCode.InvalidArgument, failure.Code);
        Assert.Equal(4, await ConfigureAsync(f, new() { ExpectedRevision = 3, ReplicaCount = 1 }));
        Assert.Equal(5, await ConfigureAsync(f, new() { RetentionSeconds = 30 }));
        await using var check = f.SystemDb();
        var policy = await check.ServingPolicies.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal((5L, 1, 30), (policy.Revision, policy.ReplicaCount, policy.RetentionSeconds));
        Assert.Equal(4, await check.AuditEvents.CountAsync(x => x.Action == "serving.policy.configured", TestContext.Current.CancellationToken));
    }

    // Concurrent declarations of different policies are serialized by the policy row lock: each is one revision and the later one is
    // the whole current policy.
    [Fact]
    public async Task Concurrent_declared_policies_commit_one_after_the_other()
    {
        await using var f = await IdentityFixture.CreateAsync();
        ServingPolicyConfiguration[] declared = [new() { ReplicaCount = 2, RetentionSeconds = 60 }, new() { ReplicaCount = 3, RetentionSeconds = 90 }];
        var revisions = await Task.WhenAll(declared.Select(configuration => ConfigureAsync(f, configuration)));
        Assert.Equal(new long[] { 2, 3 }, revisions.Order());
        var last = declared[Array.IndexOf(revisions, 3L)];
        await using var check = f.SystemDb();
        var policy = await check.ServingPolicies.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal((3L, last.ReplicaCount, last.RetentionSeconds), (policy.Revision, policy.ReplicaCount, policy.RetentionSeconds));
        Assert.Equal(2, await check.AuditEvents.CountAsync(x => x.Action == "serving.policy.configured", TestContext.Current.CancellationToken));
    }

    // Replica and retention bounds must fail without changing policy or audit, including under deployment credentials.
    [Theory]
    [InlineData(0, 300)][InlineData(4, 300)]
    [InlineData(1, 29)][InlineData(1, 3601)]
    public async Task Unsupported_policy_is_not_committed(int replicas, int retention)
    {
        await using var f = await IdentityFixture.CreateAsync();
        var error = await Assert.ThrowsAsync<OperationFailure>(() => ConfigureAsync(f, new()
        { ExpectedRevision = 1, ReplicaCount = replicas, RetentionSeconds = retention }));
        Assert.Equal(FailureCode.InvalidArgument, error.Code);
        await using var db = f.SystemDb(); Assert.Equal(1, (await db.ServingPolicies.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
        Assert.Empty(await db.AuditEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // Failure after saving policy/audit must roll back both and must not create a new durable policy revision for controllers.
    [Fact]
    public async Task Policy_and_audit_roll_back_together()
    {
        await using var f = await IdentityFixture.CreateAsync();
        var fault = new RollbackAfterSave(async (db, ct) =>
        {
            Assert.Equal(2, (await db.ServingPolicies.SingleAsync(ct)).Revision);
            Assert.Single(await db.AuditEvents.Where(x => x.Action == "serving.policy.configured").ToArrayAsync(ct));
        }, when: _ => true); // The context serves only the command, whose save is the faulted one.
        var options = new DbContextOptionsBuilder<CorfedoDbContext>(ProductDatabaseOptions.Create(f.Database.ConnectionString)).AddInterceptors(fault).Options;
        await using var work = NpgsqlDataSource.Create(f.Database.ConnectionString);
        await using (var db = new CorfedoDbContext(options, new() { Kind = DatabaseAccessKind.System }))
            await Assert.ThrowsAsync<InjectedCommitFailure>(() => Policy(db, work).RunAsync(new() { ExpectedRevision = 1, RetentionSeconds = 30 }, TestContext.Current.CancellationToken));
        Assert.True(fault.Observed);
        await using var check = f.SystemDb(); Assert.Equal(1, (await check.ServingPolicies.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
        Assert.Empty(await check.AuditEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // A changed policy fences a captured plan and publication; the old run's failed completion neither records the failure nor postpones
    // its follow-up, which runs at once under the new policy.
    [Fact]
    public async Task Policy_change_fences_old_work_and_survives_control_restart()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        var (oldLease, old) = Assert.NotNull(await f.ClaimLeaseAsync(build));
        Assert.Equal(1, old.PolicyRevision);
        await ConfigureAsync(f, new() { ExpectedRevision = 1, RetentionSeconds = 30 });
        Assert.False(await f.Control.Destination.InvokeSystemAsync(new ReconcileRepositoryPlacements { Run = old }, TestContext.Current.CancellationToken));
        Assert.False(await f.Control.Destination.InvokeSystemAsync(new PublishRepositoryBuild { Run = old }, TestContext.Current.CancellationToken));
        Assert.Empty((await f.SnapshotAsync(node)).Search);
        await f.CompleteAsync(old, failed: true);
        await f.Control.RestartAsync();
        var (currentLease, current) = Assert.NotNull(await f.ClaimLeaseAsync(build, request: false));
        Assert.Equal(2, current.PolicyRevision); Assert.True(currentLease.Epoch > oldLease.Epoch);
        Assert.True(await f.Control.Destination.InvokeSystemAsync(new ReconcileRepositoryPlacements { Run = current }, TestContext.Current.CancellationToken));
        await using var check = f.Forge.Identity.TenantDb(); var progress = await check.RepositoryReconciliations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, (await f.RepositoryRecordAsync(build.RepositoryId)).Lease.Failures); Assert.Null(progress.LastError); Assert.Equal(0, progress.EvaluatedPolicyRevision);
    }

    // A policy revision makes settled future-due records claimable without notifications or a fleet-wide rewrite; a record in failure
    // backoff waits for its backoff.
    [Fact]
    public async Task Settled_demand_is_due_after_policy_change_but_failures_keep_their_backoff()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var build = await f.AcceptAsync(); var run = Assert.IsType<FleetRepositoryRun>(await f.ClaimAsync(build));
        // A run that ends without converging waits: the record is due again later, with no failure backoff floor.
        await f.CompleteAsync(run);
        await using (var db = f.Forge.Identity.TenantDb())
            Assert.Equal(1, (await db.RepositoryReconciliations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).EvaluatedPolicyRevision);
        Assert.Null((await PostponeAsync(f, build)).NotBefore);
        Assert.Null(await f.ClaimLeaseAsync(build, request: false));
        await ConfigureAsync(f, new() { ExpectedRevision = 1, ReplicaCount = 2 });
        var (_, current) = Assert.NotNull(await f.ClaimLeaseAsync(build, request: false));
        Assert.Equal(2, current.PolicyRevision);
        await f.CompleteAsync(current, failed: true);
        Assert.NotNull((await PostponeAsync(f, build)).NotBefore);
        await ConfigureAsync(f, new() { ExpectedRevision = 2, ReplicaCount = 1 });
        Assert.Null(await f.ClaimLeaseAsync(build, request: false));
    }

    // Postpones the record by an hour: its due time, and its failure backoff floor with it when it has one.
    private static async Task<ReconcileRecord> PostponeAsync(ServingFixture f, FleetRepository build)
    {
        await f.Control.AgeAsync(f.Control.RepositorySource, new() { TenantId = build.TenantId, RepositoryId = build.RepositoryId }, TimeSpan.FromHours(-1));
        return await f.RepositoryRecordAsync(build.RepositoryId);
    }

    private static async Task<long> ConfigureAsync(IdentityFixture f, ServingPolicyConfiguration configuration)
    {
        await using var db = f.SystemDb();
        await using var work = NpgsqlDataSource.Create(f.Database.ConnectionString);
        return await Policy(db, work).RunAsync(configuration, default);
    }

    private static async Task<long> ConfigureAsync(ServingFixture f, ServingPolicyConfiguration configuration)
    {
        await using var db = f.Forge.Identity.SystemDb();
        return await f.ServingPolicy(db).RunAsync(configuration, default);
    }

    // The serving policy change over a work store of its own, as the serving policy command builds it.
    private static ConfigureServingPolicyHandler Policy(CorfedoDbContext db, NpgsqlDataSource work) => new(db, new AuditLog(TimeProvider.System),
        new FleetDemand(new ReconcileOperations(new PostgreSqlWorkStore(work, DurableWork.Schema, NullLoggerFactory.Instance, TimeProvider.System, WorkSchemaMode.Verify))));
}
