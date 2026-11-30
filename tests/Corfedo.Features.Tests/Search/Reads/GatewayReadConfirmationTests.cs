using Microsoft.Extensions.DependencyInjection;
using Corfedo.Testing.Time;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Postgres;
using System.Data.Common;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Reads;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Corfedo.Contracts.Repositories;

namespace Corfedo.Features.Tests.Search.Reads;

[Trait("Category", "Integration")]
public sealed class GatewayReadConfirmationTests
{
    // Publication during an external read cannot substitute a build; confirmation keeps retained pins, also after RetainUntil for a
    // read admitted before it, and a read admitted after RetainUntil is stale. Expiry needs no background work.
    [Fact]
    public async Task Cutover_preserves_exact_build_and_retirement_expires_without_background_work()
    {
        var clock = new TestTimeProvider();
        var capture = new DatabaseCommandCapture(); await using var f = await ServingFixture.CreateAsync(TestOperations.Register, gatewayInterceptor: capture, time: clock);
        var firstNode = await f.RegisterSearchAsync(); var first = await f.AcceptAsync();
        await f.ReconcileAsync(first); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(firstNode))); Assert.True(await f.PublishAsync(first));
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(firstNode)));
        var original = await PrepareAsync(f);
        var second = await f.AcceptAsync();
        await f.ReconcileAsync(second); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(firstNode))); Assert.True(await f.PublishAsync(second));
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(firstNode)));
        await f.Forge.WaitForReadStateAsync();
        capture.Reset(); var confirmed = await ConfirmAsync(f, original);
        var retained = Assert.Single(confirmed.Repositories);
        Assert.Equal(first.TargetBuildId, retained.BuildId); Assert.Equal(firstNode.Node.NodeId, retained.Node!.NodeId);
        Assert.Equal(original.AdmittedAt, confirmed.AdmittedAt); Assert.Equal(original.ExpiresAt, confirmed.ExpiresAt);
        Assert.Empty(capture.Commands);
        await using (var db = f.Forge.Identity.SystemDb())
        { var policy = await db.ServingPolicies.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); policy.RetentionSeconds = 30; policy.Revision++; await db.SaveAuthorityAsync(); }
        var lowerPolicy = await ConfirmAsync(f, confirmed);
        Assert.Equal(confirmed.ExpiresAt, lowerPolicy.ExpiresAt); Assert.Equal(retained.RetainUntil, lowerPolicy.Repositories[0].RetainUntil);
        // A controlled short promise is installed with authority before admission. Expiry then needs no SQL mutation or sweep.
        await using (var db = f.Forge.Identity.TenantDb())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await db.RepositoryPublications.ExecuteUpdateAsync(u => u.SetProperty(x => x.RetainUntil, DateTimeOffset.UtcNow.AddSeconds(3)), cancellationToken: TestContext.Current.CancellationToken);
            var state = await db.TenantRoutingStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            state.Revision++;
            await db.SaveAuthorityAsync();
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        await f.Forge.WaitForReadStateAsync();
        var late = await f.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead { Address = new() { Repository = await f.RepositoryNameAsync() },
            ContinuedBuild = first.TargetBuildId }, TestContext.Current.CancellationToken);
        Assert.False(late.Address!.Stale);
        Assert.Equal(Assert.Single(late.Repositories).RetainUntil, late.ExpiresAt); Assert.True(late.ExpiresAt < late.AdmittedAt.AddSeconds(300));
        await f.Forge.StopFeedAsync(); clock.Advance(TimeSpan.FromSeconds(4)); capture.Reset();
        var kept = await f.Forge.GatewayReads.ConfirmAsync(new ConfirmCodeRead { Snapshot = late }, TestContext.Current.CancellationToken);
        Assert.Equal(first.TargetBuildId, Assert.Single(kept.Repositories).BuildId); Assert.Equal(firstNode.Node.NodeId, Assert.Single(kept.Repositories[0].Replicas).Node.NodeId);
        Assert.False(kept.Address!.Stale); Assert.Equal(late.ExpiresAt, kept.ExpiresAt);
        var expired = await f.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead { Address = new() { Repository = await f.RepositoryNameAsync() },
            ContinuedBuild = first.TargetBuildId }, TestContext.Current.CancellationToken);
        Assert.True(expired.Address!.Stale); Assert.Null(Assert.Single(expired.Repositories).BuildId); AssertCompact(capture);
    }

    // Revoked repositories leave search delivery, strict reads deny, and neither newly granted nor re-granted members can enter a reduced descendant snapshot.
    [Fact]
    public async Task Scope_reduction_is_monotonic_and_never_grants_pinned_read_access()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var second = await CatalogTestData.AddRepositoryAsync(f.Forge.Identity, external: "second");
        await using (var db = f.Forge.Identity.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == f.Forge.Identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Member;
            foreach (var id in new[] { f.RepositoryId, second }) db.RepositoryActorGrants.Add(new() { TenantId = f.Tenant, ActorId = f.Forge.Identity.Actor, RepositoryId = id });
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++; await db.SaveAuthorityAsync();
        }
        var original = await PrepareAsync(f); Assert.Equal(2, original.Repositories.Count);
        await using (var db = f.Forge.Identity.TenantDb())
        {
            db.Remove(await db.RepositoryActorGrants.SingleAsync(x => x.RepositoryId == f.RepositoryId, cancellationToken: TestContext.Current.CancellationToken));
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++; await db.SaveAuthorityAsync();
        }
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => ConfirmAsync(f, original))).Code);
        var reduced = await ConfirmAsync(f, original, reduce: true);
        Assert.True(reduced.ScopeReduced); Assert.Equal(second, Assert.Single(reduced.Repositories).RepositoryId);
        Assert.Equal(2, original.Repositories.Count); Assert.False(original.ScopeReduced);
        await CatalogTestData.AddRepositoryAsync(f.Forge.Identity, external: "newly-visible");
        await using (var db = f.Forge.Identity.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == f.Forge.Identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Administrator;
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++; await db.SaveAuthorityAsync();
        }
        var descendant = await ConfirmAsync(f, reduced, reduce: true);
        Assert.True(descendant.ScopeReduced); Assert.Equal(second, Assert.Single(descendant.Repositories).RepositoryId);
        Assert.Equal(reduced.ExpiresAt, descendant.ExpiresAt);
        long revision;
        await using (var db = f.Forge.Identity.TenantDb()) revision = (await db.Repositories.SingleAsync(x => x.RepositoryId == second, cancellationToken: TestContext.Current.CancellationToken)).Revision;
        await f.Forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = second, ExpectedRevision = revision }, f.Forge.Identity.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => ConfirmAsync(f, descendant, reduce: true))).Code);
    }

    // Live node expiry or negative readiness makes delivered pins explicitly unavailable; unchanged scalar expiry requires only one compact command.
    [Theory]
    [InlineData("heartbeat")] [InlineData("credential")] [InlineData("negative-ready")]
    public async Task Node_authority_is_checked_after_the_external_read(string fault)
    {
        var capture = new DatabaseCommandCapture(); await using var f = await ServingFixture.CreateAsync(TestOperations.Register, gatewayInterceptor: capture);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); Assert.True(await f.PublishAsync(build));
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); var original = await PrepareAsync(f);
        if (fault == "negative-ready")
        {
            var report = ServingFixture.Ready(await f.SnapshotAsync(node)); report.Artifacts[0].State = PlacementState.Failed; await f.ReportAsync(report);
        }
        else
        {
            await using var db = f.Forge.Identity.SystemDb();
            if (fault == "heartbeat") await db.EngineNodes.Where(x => x.NodeId == node.Node.NodeId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.LastHeartbeatAt, DateTimeOffset.UtcNow.AddMinutes(-1)), cancellationToken: TestContext.Current.CancellationToken);
            else await db.EngineNodes.Where(x => x.NodeId == node.Node.NodeId).ExecuteUpdateAsync(u =>
                u.SetProperty(x => x.RevokedBefore, DateTimeOffset.UtcNow.AddSeconds(1)), cancellationToken: TestContext.Current.CancellationToken);
            await f.SweepAsync();
        }
        await f.Forge.WaitForReadStateAsync();
        capture.Reset(); var confirmed = await ConfirmAsync(f, original);
        Assert.Equal(build.TargetBuildId, Assert.Single(confirmed.Repositories).BuildId); Assert.Empty(confirmed.Repositories[0].Replicas);
        if (fault != "negative-ready") AssertCompact(capture);
        else Assert.DoesNotContain(capture.Commands, sql => sql.Contains("Gateway compact authority", StringComparison.Ordinal));
    }

    // Whole-caller revocation denies every delivery, including reduced search scope, even with unchanged access revisions and a warm snapshot.
    [Fact]
    public async Task Actor_disablement_evicts_product_access_before_confirmation()
    {
        var capture = new DatabaseCommandCapture(); await using var f = await ServingFixture.CreateAsync(TestOperations.Register, gatewayInterceptor: capture);
        var original = await PrepareAsync(f);
        capture.Reset();
        await using (var db = f.Forge.Identity.SystemDb())
        {
            (await db.Actors.SingleAsync(x => x.ActorId == f.Forge.Identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).State = ActorState.Disabled;
            await db.SaveAuthorityAsync();
        }
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => ConfirmAsync(f, original, reduce: true))).Code);
        // The actor row refreshed the tenant authorization from current product state in the background, not in the request.
        Assert.Contains(capture.BackgroundCommands, x => x.Sql.Contains("Tenant authorization actors", StringComparison.Ordinal));
        Assert.DoesNotContain(capture.Commands, sql => sql.Contains("Tenant authorization", StringComparison.Ordinal));
    }

    // Independent continuity identifiers cannot share a captured view.
    [Fact]
    public async Task Captured_view_is_bound_to_the_original_continuity()
    {
        var capture = new DatabaseCommandCapture(); await using var f = await ServingFixture.CreateAsync(TestOperations.Register, gatewayInterceptor: capture);
        var original = await PrepareAsync(f);
        var other = f.Forge.Identity.Authority with { ContinuityId = Guid.NewGuid() };
        Assert.Single((await f.Forge.ReadServices(other).GetRequiredService<CodeReads>().PrepareAsync(new PrepareCodeRead(), TestContext.Current.CancellationToken)).Repositories);
        capture.Reset();
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => f.Forge.ReadServices(other).GetRequiredService<CodeReads>().ConfirmAsync(new ConfirmCodeRead { Snapshot = original }, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Empty(capture.Commands);
    }

    // A repository with no build at admission must remain unavailable for that operation even if its initial publication completes before delivery.
    [Fact]
    public async Task Initial_publication_does_not_fill_an_absent_captured_pin()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var original = await PrepareAsync(f);
        Assert.Null(Assert.Single(original.Repositories).BuildId);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); Assert.True(await f.PublishAsync(build));
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        var confirmed = Assert.Single((await ConfirmAsync(f, original)).Repositories);
        Assert.Null(confirmed.BuildId); Assert.Empty(confirmed.Replicas);
        Assert.Equal(build.TargetBuildId, Assert.Single((await PrepareAsync(f)).Repositories).BuildId);
    }

    // A re-grant racing the changed-routing capture cannot reintroduce a member already removed by the same confirmation's first authority read.
    [Fact]
    public async Task Regrant_during_confirmation_cannot_undo_observed_scope_reduction()
    {
        var barrier = new RegrantDuringCapture(); await using var f = await ServingFixture.CreateAsync(TestOperations.Register, gatewayInterceptor: barrier);
        var second = await CatalogTestData.AddRepositoryAsync(f.Forge.Identity, external: "second");
        await using (var db = f.Forge.Identity.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == f.Forge.Identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Member;
            foreach (var id in new[] { f.RepositoryId, second }) db.RepositoryActorGrants.Add(new() { TenantId = f.Tenant, ActorId = f.Forge.Identity.Actor, RepositoryId = id });
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++; await db.SaveAuthorityAsync();
        }
        var original = await PrepareAsync(f);
        await using (var db = f.Forge.Identity.TenantDb())
        {
            db.Remove(await db.RepositoryActorGrants.SingleAsync(x => x.RepositoryId == f.RepositoryId, cancellationToken: TestContext.Current.CancellationToken));
            (await db.Repositories.SingleAsync(x => x.RepositoryId == second, cancellationToken: TestContext.Current.CancellationToken)).CurrentName = "renamed/second";
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++; await db.SaveAuthorityAsync();
        }
        var reduced = await ConfirmAsync(f, original, reduce: true);
        Assert.Equal(second, Assert.Single(reduced.Repositories).RepositoryId);
        // The rename refreshes the tenant authorization; the re-grant commits while that refresh reads.
        barrier.DuringRead = async () =>
        {
            await using var db = f.Forge.Identity.TenantDb();
            db.RepositoryActorGrants.Add(new() { TenantId = f.Tenant, ActorId = f.Forge.Identity.Actor, RepositoryId = f.RepositoryId });
            (await db.TenantAccessStates.SingleAsync()).Revision++; await db.SaveAuthorityAsync();
        };
        await using (var db = f.Forge.Identity.TenantDb())
        {
            (await db.Repositories.SingleAsync(x => x.RepositoryId == second, cancellationToken: TestContext.Current.CancellationToken)).CurrentName = "current/second";
            await db.SaveAuthorityAsync();
        }
        await f.Forge.WaitForReadStateAsync();
        var confirmed = await ConfirmAsync(f, reduced, reduce: true);
        Assert.True(barrier.Observed); Assert.True(confirmed.ScopeReduced); Assert.Equal(second, Assert.Single(confirmed.Repositories).RepositoryId);
        Assert.Equal(2, (await PrepareAsync(f)).Repositories.Count);
    }

    private static async Task<PreparedCodeRead> PrepareAsync(ServingFixture f)
    {
        await f.Forge.WaitForReadStateAsync();
        return await f.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead());
    }
    private static async Task<PreparedCodeRead> ConfirmAsync(ServingFixture f, PreparedCodeRead original, bool reduce = false)
    {
        await f.Forge.WaitForReadStateAsync();
        return await f.Forge.GatewayReads.ConfirmAsync(new ConfirmCodeRead { Snapshot = original, AllowScopeReduction = reduce });
    }
    private static void AssertCompact(DatabaseCommandCapture capture)
    {
        Assert.Empty(capture.Commands);
        Assert.Equal(0, capture.TransactionStarts); Assert.Equal(0, capture.TransactionCommits); Assert.Equal(0, capture.TransactionRollbacks);
    }
    private sealed class RegrantDuringCapture : DbCommandInterceptor
    {
        public Func<Task>? DuringRead { get; set; }
        public bool Observed { get; private set; }
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData data,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (DuringRead is { } action && command.CommandText.Contains("Tenant authorization repositories", StringComparison.Ordinal))
            { DuringRead = null; await action(); Observed = true; }
            return result;
        }
    }
}
