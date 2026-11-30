using Corfedo.Testing.Identity;
using Corfedo.Testing.Processes;
using Corfedo.Work;
using Corfedo.Work.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Features.Indexing.Claims;

namespace Corfedo.Features.Tests.Indexing;

/// <summary>
/// Reads and ages build leases through Control's registered build lease source. Corfedo Work takes lease times from the database clock, so
/// reads compare them with <see cref="LeaseRecord.ReadAt"/> and ageing moves them as if time had passed for one build.
/// </summary>
internal static class BuildLeaseRecords
{
    public static LeaseSource<Guid> Source(EngineControlFixture control) => control.Services.GetRequiredService<BuildLeaseSource>().Source;

    /// <summary>The build's Corfedo Work lease fields.</summary>
    public static async Task<LeaseRecord> ReadAsync(EngineControlFixture control, Guid build, CancellationToken cancellationToken = default) =>
        await control.Services.GetRequiredService<LeaseOperations>().ReadAsync(Source(control), build, cancellationToken)
        ?? throw new InvalidOperationException($"Build {build} has no lease record.");

    /// <summary>The lease fields of the fixture's only build.</summary>
    public static async Task<LeaseRecord> ReadAsync(EngineControlFixture control, CancellationToken cancellationToken = default)
    {
        await using var db = control.Identity.SystemDb();
        return await ReadAsync(control, await db.IndexBuilds.IgnoreQueryFilters().Select(x => x.BuildId).SingleAsync(cancellationToken), cancellationToken);
    }

    /// <summary>Moves every Corfedo Work time of the build back by <paramref name="by"/>; a negative span postpones it.</summary>
    public static async Task AgeAsync(EngineControlFixture control, Guid build, TimeSpan by, CancellationToken cancellationToken = default) =>
        Assert.True(await new RecordAgeing(control.Services.GetRequiredService<IWorkStore>()).AgeAsync(Source(control), build, by, cancellationToken));

    /// <summary>Ages the build so that it became due <paramref name="overdue"/> ago; it must have a due time.</summary>
    public static async Task DueAsync(EngineControlFixture control, Guid build, TimeSpan overdue, CancellationToken cancellationToken = default)
    {
        var lease = await ReadAsync(control, build, cancellationToken);
        Assert.NotNull(lease.DueAt);
        await AgeAsync(control, build, lease.DueAt.Value - lease.ReadAt + overdue, cancellationToken);
    }

    /// <summary>Ages every build that has a due time so that it became due a second ago.</summary>
    public static async Task DueAsync(EngineControlFixture control, CancellationToken cancellationToken = default)
    {
        foreach (var (build, lease) in await ReadAllAsync(control, cancellationToken))
            if (lease.DueAt is { } due) await AgeAsync(control, build, due - lease.ReadAt + TimeSpan.FromSeconds(1), cancellationToken);
    }

    /// <summary>Ages every held build lease so that it expired a second ago, without waiting for its settlement.</summary>
    public static async Task ExpireLeasesAsync(EngineControlFixture control, CancellationToken cancellationToken = default)
    {
        foreach (var (build, lease) in await ReadAllAsync(control, cancellationToken))
            if (lease.ExpiresAt is { } expires && expires > lease.ReadAt)
                await AgeAsync(control, build, expires - lease.ReadAt + TimeSpan.FromSeconds(1), cancellationToken);
    }

    /// <summary>Ages every held build lease so that it expired, and waits until Control has settled each one.</summary>
    public static async Task ExpireAsync(EngineControlFixture control, CancellationToken cancellationToken = default)
    {
        await ExpireLeasesAsync(control, cancellationToken);
        await SettledAsync(control.Identity);
    }

    /// <summary>
    /// Waits until no expired build lease is left unsettled. Corfedo Work's lease reads carry no settlement state, so this reads its
    /// columns.
    /// </summary>
    public static Task SettledAsync(IdentityFixture identity) => Eventual.UntilAsync(async () =>
    {
        await using var db = identity.SystemDb();
        return !await db.Database.SqlQueryRaw<bool>(
            "SELECT EXISTS (SELECT 1 FROM indexing.builds WHERE \"LeaseOutstanding\" = 1 AND \"LeaseExpiresAt\" <= clock_timestamp()) AS \"Value\"").SingleAsync();
    }, "Control to settle the expired build leases", TimeSpan.FromSeconds(30));

    private static async Task<IReadOnlyDictionary<Guid, LeaseRecord>> ReadAllAsync(EngineControlFixture control, CancellationToken cancellationToken)
    {
        await using var db = control.Identity.SystemDb();
        var builds = await db.IndexBuilds.IgnoreQueryFilters().Select(x => x.BuildId).ToListAsync(cancellationToken);
        return await control.Services.GetRequiredService<LeaseOperations>().ReadManyAsync(Source(control), builds, cancellationToken);
    }
}
