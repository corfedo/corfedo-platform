using Corfedo.Features.Fleet.Publication;
using Corfedo.Features.Fleet.Reconciliation;
using Corfedo.Testing.Processes;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Fleet.Controller;

[Trait("Category", "Integration")]
public sealed class FleetLeaseBoundaryTests
{
    // Hold an unchanged record row until its lease's database deadline passes, after observing the contender's actual PostgreSQL lock wait.
    // Renewal, failed completion, placement and publication must refuse the expired owner, preserve authority and permit takeover.
    [Theory]
    [InlineData("renew")][InlineData("complete")][InlineData("place")][InlineData("publish")]
    public async Task Expiry_during_an_unchanged_claim_row_lock_wait_cannot_grant_authority(string operation)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        Func<Task<RenewResult>>? renew = null;
        var leases = f.Control.Services.GetRequiredService<LeaseOperations>();
        if (operation == "publish")
        {
            Assert.True(await f.ReconcileAsync(build));
            await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        }
        var (lease, run) = Assert.NotNull(await f.ClaimLeaseAsync(build));
        var epoch = lease.Epoch;
        if (operation == "renew") renew = () => leases.RenewAsync(lease).AsTask();
        var before = await f.SnapshotAsync(node);
        await f.ExpireLeaseInAsync(TimeSpan.FromMilliseconds(1500));
        await using var db = f.Forge.Identity.TenantDb();
        await using var held = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await db.Database.SqlQuery<long>($"""
            SELECT "LeaseEpoch" AS "Value" FROM serving.repository_reconciliation
            WHERE "TenantId" = {f.Tenant} AND "RepositoryId" = {f.RepositoryId} FOR UPDATE
            """).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = operation switch
        {
            "renew" => Task.CompletedTask,
            "complete" => f.CompleteAsync(run, failed: true),
            "publish" => f.Control.Destination.InvokeSystemAsync(new PublishRepositoryBuild { Run = run }, deadline.Token).AsTask(),
            _ => f.Control.Destination.InvokeSystemAsync(new ReconcileRepositoryPlacements { Run = run }, deadline.Token).AsTask()
        };
        await using var observer = f.Forge.Identity.TenantDb();
        // A renewal does not wait for the held row: it is busy and extends nothing. The other operations wait for it.
        if (renew is not null) Assert.Equal(RenewOutcome.Busy, (await renew()).Outcome);
        else
            await Eventual.UntilAsync(async () => await observer.Database.SqlQueryRaw<bool>(
                "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock') AS \"Value\"").SingleAsync(deadline.Token),
                "lease operation waiting on the held row", TimeSpan.FromSeconds(3));
        await Eventual.UntilAsync(() => f.LeaseEndedAsync(), "database lease expiry while the row is locked", TimeSpan.FromSeconds(3));
        await held.CommitAsync(TestContext.Current.CancellationToken);
        if (renew is not null) Assert.Equal(RenewOutcome.Lost, (await renew()).Outcome);
        else await Assert.ThrowsAsync<LeaseLostException>(() => pending);
        Assert.Equal(before, await f.SnapshotAsync(node));
        Assert.Null((await observer.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ServingBuildId);
        Assert.False(await observer.AuditEvents.AnyAsync(x => x.Action == "serving.build.published", cancellationToken: TestContext.Current.CancellationToken));
        // A takeover by the same owner allocates the next epoch, and the lost run recorded no failure.
        Assert.Equal(epoch + 1, Assert.NotNull(await f.ClaimLeaseAsync(build, request: false)).Lease.Epoch);
        Assert.Equal(0, (await f.RepositoryRecordAsync(f.RepositoryId)).Lease.Failures);
    }
}
