using Corfedo.Data.Entities.System;
using Corfedo.Features.Fleet;
using Corfedo.Runtime.Changes;
using Corfedo.Testing.Execution;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Fleet.Serving;

[Trait("Category", "Integration")]
public sealed class ChangeFeedRetentionTests
{
    // The sweep job removes every row older than retention in batches, keeps recent rows, and concurrent runs are idempotent.
    [Fact]
    public async Task Sweep_removes_only_expired_rows_idempotently()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using (var db = fixture.SystemDb())
        {
            ChangeFeed.Record(db, ChangeKind.Node, null, "recent", 1);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            // More expired rows than one batch, so a run deletes until a batch is not full.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO system.change_feed ("Kind", "Key", "Revision", "CreatedAt")
                SELECT {(short)ChangeKind.Node}, 'old-' || i, 1, now() - interval '2 hours' FROM generate_series(1, {SweepChangeFeedHandler.BatchSize + 1}) AS i
                """, TestContext.Current.CancellationToken);
        }
        var options = new ChangeFeedOptions();
        await using var jobs = await TestJobs.StartAsync(fixture.Database.ConnectionString);
        async Task Sweep()
        {
            await using var hold = await jobs.HoldAsync(cancellationToken: TestContext.Current.CancellationToken);
            await using var db = fixture.SystemDb();
            await new SweepChangeFeedHandler(db, options).RunAsync(new(), hold.Run, TestContext.Current.CancellationToken);
        }
        await Task.WhenAll(Sweep(), Sweep());
        await using var check = fixture.SystemDb();
        Assert.Equal(["recent"], await check.ChangeFeed.Select(x => x.Key!).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }
}
