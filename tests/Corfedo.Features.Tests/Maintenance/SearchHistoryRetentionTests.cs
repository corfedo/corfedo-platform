using System.Security.Cryptography;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Maintenance;
using Corfedo.Testing.Execution;
using Corfedo.Work;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Maintenance;

[Trait("Category", "Integration")]
public sealed class SearchHistoryRetentionTests
{
    [Fact]
    public async Task Entries_older_than_the_cutoff_are_deleted_across_tenants_in_batches_and_the_cutoff_itself_is_kept()
    {
        await using var f = await IdentityFixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await using var db = f.SystemDb();
        var cutoff = await NowAsync(db, ct) - TimeSpan.FromDays(90);
        db.SearchHistoryEntries.AddRange(
            Entry(f.Tenant, f.Actor, "at-cutoff", cutoff), Entry(f.Tenant, f.Actor, "after-cutoff", cutoff.AddSeconds(1)),
            Entry(f.Tenant, f.Actor, "one-microsecond-before", cutoff.AddTicks(-10)), Entry(f.OtherTenant, f.Actor, "other-tenant-old", cutoff.AddDays(-1)),
            Entry(f.Tenant, f.Actor, "old-1", cutoff.AddDays(-2)), Entry(f.Tenant, f.Actor, "old-2", cutoff.AddDays(-30)), Entry(f.OtherTenant, f.Actor, "old-3", cutoff.AddDays(-365)),
            // History outlives the membership; the actor has none in this workspace.
            Entry(f.Tenant, f.OtherActor, "former-member-old", cutoff.AddDays(-3)));
        await db.SaveChangesAsync(ct);

        await SearchHistoryRetentionExecutor.DeleteBeforeAsync(db, cutoff, batchSize: 2, ct);

        Assert.Equal(["after-cutoff", "at-cutoff"], await QueriesAsync(db, ct));
    }

    [Fact]
    public async Task The_job_keeps_ninety_days_of_history_by_database_time()
    {
        await using var f = await IdentityFixture.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await using var db = f.SystemDb();
        var now = await NowAsync(db, ct);
        db.SearchHistoryEntries.AddRange(Entry(f.Tenant, f.Actor, "recent", now.AddDays(-89)), Entry(f.Tenant, f.Actor, "expired", now.AddDays(-91)),
            Entry(f.OtherTenant, f.Actor, "expired-other", now.AddDays(-91)));
        await db.SaveChangesAsync(ct);

        var executor = new SearchHistoryRetentionExecutor(db, new() { BatchSize = 1 });
        await using var jobs = await TestJobs.StartAsync(f.Database.ConnectionString);
        await using var job = await jobs.HoldAsync(cancellationToken: ct);
        var result = (await executor.RunAsync(new(), job.Run, ct)).Result!;

        Assert.Equal(JobResultKind.Completed, result.Kind);
        Assert.Equal(["recent"], await QueriesAsync(db, ct));
    }

    private static Task<DateTimeOffset> NowAsync(CorfedoDbContext db, CancellationToken ct) =>
        db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);

    private static async Task<string[]> QueriesAsync(CorfedoDbContext db, CancellationToken ct) =>
        [.. (await db.Database.SqlQuery<string>($"SELECT \"Query\" AS \"Value\" FROM catalog.search_history").ToArrayAsync(ct)).Order()];

    private static SearchHistoryEntry Entry(Guid tenant, Guid actor, string query, DateTimeOffset submitted) => new()
    {
        EntryId = Guid.NewGuid(), TenantId = tenant, ActorId = actor, Query = query, CanonicalHash = RandomNumberGenerator.GetBytes(32),
        LastSubmittedAt = submitted
    };
}
