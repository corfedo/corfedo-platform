using Corfedo.Features.Search.State;
using Corfedo.Runtime.Snapshots;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Corfedo.Testing.Application.Execution;

namespace Corfedo.Features.Tests.Access;

[Trait("Category", "Integration")]
public sealed class AccessOperationsTests
{
    [Fact]
    public async Task Membership_revision_audit_and_change_commit_together()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await BuildHost(fixture);
        await host.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var result = await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(Suspend(fixture), new TrustedInvocation(AccessTransport.TestSender(), fixture.Authority), TestContext.Current.CancellationToken);
            Assert.Equal(2, result.AccessRevision);
            await using var db = fixture.TenantDb();
            Assert.Equal(MembershipState.Suspended, (await db.Memberships.SingleAsync(x => x.ActorId == fixture.OtherActor, cancellationToken: TestContext.Current.CancellationToken)).State);
            Assert.Equal(2, (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
            var audit = await db.AuditEvents.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(fixture.Actor, audit.ActorId);
            Assert.Equal(fixture.OtherActor.ToString("D"), audit.SubjectKey);
            Assert.Equal(1, await QueueCount(fixture));
        }
        finally { await host.StopAsync(TestContext.Current.CancellationToken); }
    }

    [Fact]
    public async Task Failure_after_SQL_save_rolls_back_membership_revision_audit_and_change()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var failure = new RollbackAfterSave(async (db, cancellationToken) =>
        {
            Assert.Equal(2, (await db.TenantAccessStates.SingleAsync(cancellationToken)).Revision);
            Assert.Single(await db.AuditEvents.ToListAsync(cancellationToken));
            Assert.Single(await db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).ToListAsync(cancellationToken));
        });
        using var host = await BuildHost(fixture, failure);
        await host.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await InvocationFailures.InternalAsync<InjectedCommitFailure>(async () => await host.Services.GetRequiredService<OperationInvoker>()
                .InvokeAsync(Suspend(fixture), new TrustedInvocation(AccessTransport.TestSender(), fixture.Authority), TestContext.Current.CancellationToken));
            Assert.True(failure.Observed);
            await using var db = fixture.TenantDb();
            Assert.Equal(MembershipState.Active, (await db.Memberships.SingleAsync(x => x.ActorId == fixture.OtherActor, cancellationToken: TestContext.Current.CancellationToken)).State);
            Assert.Equal(1, (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
            Assert.Empty(await db.AuditEvents.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(0, await QueueCount(fixture));
        }
        finally { await host.StopAsync(TestContext.Current.CancellationToken); }
    }

    [Fact]
    public async Task Concurrent_edits_with_one_expected_revision_have_one_winner()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await BuildHost(fixture);
        await host.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var destination = host.Services.GetRequiredService<OperationInvoker>();
            async Task<string> Execute()
            {
                try { await destination.InvokeAsync(Suspend(fixture), new TrustedInvocation(AccessTransport.TestSender(), fixture.Authority)); return "committed"; }
                catch (OperationFailure failure) { return failure.Code.PublicName(); }
            }
            Assert.Equal(new[] { "committed", "revision_changed" }, (await Task.WhenAll(Execute(), Execute())).Order().ToArray());
            await using var db = fixture.TenantDb();
            Assert.Single(await db.AuditEvents.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        finally { await host.StopAsync(TestContext.Current.CancellationToken); }
    }

    [Fact]
    public async Task Last_administrator_cannot_be_removed_and_a_noop_does_not_advance_revision()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await BuildHost(fixture);
        await host.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var destination = host.Services.GetRequiredService<OperationInvoker>();
            var error = await Assert.ThrowsAsync<OperationFailure>(async () => await destination.InvokeAsync(Suspend(fixture) with { ActorId = fixture.Actor }, new TrustedInvocation(AccessTransport.TestSender(), fixture.Authority), TestContext.Current.CancellationToken));
            Assert.Equal(FailureCode.Conflict, error.Code);
            var unchanged = await destination.InvokeAsync(Suspend(fixture) with { State = AccessMemberState.Active }, new TrustedInvocation(AccessTransport.TestSender(), fixture.Authority), TestContext.Current.CancellationToken);
            Assert.Equal(1, unchanged.AccessRevision);
            await using var db = fixture.TenantDb();
            Assert.Empty(await db.AuditEvents.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(0, await QueueCount(fixture));
        }
        finally { await host.StopAsync(TestContext.Current.CancellationToken); }
    }

    // The Gateway's own cache and a second replica's cache both follow the committed feed row.
    [Fact]
    public async Task Committed_change_evicts_multiple_cache_replicas()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var first = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        await using var second = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var a = first.Services.GetRequiredService<SnapshotStore<Guid, TenantAuthorization>>();
        var b = second.Services.GetRequiredService<SnapshotStore<Guid, TenantAuthorization>>();
        Assert.Equal(1, await AccessRevisionAsync(a, fixture));
        Assert.Equal(1, await AccessRevisionAsync(b, fixture));
        await first.Local.InvokeAsync(Suspend(fixture), fixture.Authority, TestContext.Current.CancellationToken);
        await Eventual.UntilAsync(async () => await AccessRevisionAsync(a, fixture) == 2
            && await AccessRevisionAsync(b, fixture) == 2, "committed change on both replicas");
    }

    // The writer exits immediately after commit; the change is already durable and announced to a running replica.
    [Fact]
    public async Task Process_exit_after_commit_still_reaches_running_replicas()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var runtimeConnection = await fixture.Database.CreateRuntimeConnectionAsync();
        await using var replica = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var cache = replica.Services.GetRequiredService<SnapshotStore<Guid, TenantAuthorization>>();
        Assert.Equal(1, await AccessRevisionAsync(cache, fixture));
        var input = System.Text.Json.JsonSerializer.Serialize(new CrashMembershipInput
        {
            Authority = fixture.Authority, Change = Suspend(fixture)
        });
        var child = await TestProcess.RunAsync("dotnet", [typeof(AccessOperationsTests).Assembly.Location, "crash-after-membership-commit"],
            new Dictionary<string, string>
            {
                ["CORFEDO_CRASH_TEST_POSTGRES"] = runtimeConnection,
                ["CORFEDO_CRASH_TEST_AUTHENTICATION"] = await fixture.Database.CreateAuthenticationConnectionAsync()
            }, input, TimeSpan.FromSeconds(45));
        Assert.True(child.ExitCode == 73, $"Expected post-commit exit; child returned {child.ExitCode}: {child.Output}");
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(2, (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
            Assert.Single(await db.AuditEvents.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        Assert.Equal(1, await QueueCount(fixture));
        await Eventual.UntilAsync(async () => await AccessRevisionAsync(cache, fixture) == 2, "committed change after producer exit");
    }

    private static async Task<long> AccessRevisionAsync(SnapshotStore<Guid, TenantAuthorization> store, IdentityFixture fixture) =>
        (await store.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken))!.Evaluate(fixture.Authority, RepositoryPermissions.None).Product.AccessRevision;

    private static ChangeMembershipRequest Suspend(IdentityFixture fixture) => new()
    {
        ActorId = fixture.OtherActor, Role = AccessMemberRole.Member, State = AccessMemberState.Suspended, ExpectedAccessRevision = 1
    };

    private static Task<int> QueueCount(IdentityFixture fixture) =>
        ChangeFeedReplica.CountAsync(fixture.Database.ConnectionString, Corfedo.Data.Entities.System.ChangeKind.MemberAccess);

    private static async Task<IHost> BuildHost(IdentityFixture fixture, IInterceptor? interceptor = null) =>
        await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, interceptor);

}
