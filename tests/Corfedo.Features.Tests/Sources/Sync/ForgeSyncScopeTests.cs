using Corfedo.Contracts.Sources;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Sources.Sync;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Sources.Sync;

/// <summary>
/// The budget scope job: turns of the connections that share a scope, turns of one connection's categories of work, scope waits,
/// scope membership and the job fence.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ForgeSyncScopeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // One page or repository per slice and four pages per listing, so each run keeps its connection busy for several slices. Every
    // connection uses the fixture's GitHub App installation, so all share one budget scope.
    private static async Task<ForgeTestFixture> CreateAsync()
    {
        var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register,
            configuration: new Dictionary<string, string?> { ["Sources:Forge:Sync:PagesPerSlice"] = "1", ["Sources:Forge:Sync:RepositoriesPerSlice"] = "1" });
        for (var page = 1; page <= 4; page++)
            fixture.Pages[page] = new() { Repositories = [ForgeTestFixture.Repository(40 + page)], HasMore = page < 4 };
        foreach (var id in new[] { "41", "42", "43", "44" }) fixture.BuildRepositories[id] = ForgeTestFixture.Repository(long.Parse(id, System.Globalization.CultureInfo.InvariantCulture));
        return fixture;
    }

    // A connection with one rule, in the fixture's tenant or in another tenant the actor then administers.
    private static async Task<DiscoveryRuleSnapshot> RuleAsync(ForgeTestFixture fixture, string name, Guid? tenant = null, bool automatic = false)
    {
        if (tenant is { } other)
        {
            await using var db = fixture.Identity.TenantDb(other);
            (await db.Memberships.SingleAsync(Ct)).Role = MembershipRole.Administrator;
            await db.SaveChangesAsync(Ct);
        }
        var authority = fixture.Identity.Authority with { TenantId = tenant ?? fixture.Identity.Tenant };
        var connection = (await fixture.Gateway(false).InvokeAsync(fixture.Input() with { Name = name }, authority, Ct)).Connection;
        return (await fixture.Gateway(false).InvokeAsync(new SaveDiscoveryRuleRequest { ForgeConnectionId = connection.ForgeConnectionId, Name = name,
            IndexAutomatically = automatic }, authority, Ct)).Rule;
    }

    private static async Task RequestAsync(ForgeTestFixture fixture, DiscoveryRuleSnapshot rule, SourceSyncKind kind = SourceSyncKind.Discovery, Guid? tenant = null) =>
        await fixture.Gateway(false).InvokeAsync(new RequestForgeSyncRequest { ForgeConnectionId = rule.ForgeConnectionId, Kind = kind,
            RuleId = kind == SourceSyncKind.Discovery ? rule.RuleId : null }, fixture.Identity.Authority with { TenantId = tenant ?? fixture.Identity.Tenant }, Ct);

    private static IQueryable<ForgeConnection> Connections(CorfedoDbContext db) => db.ForgeConnections.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation]);

    // Runs the scope job once per slice and returns the connection served by each run with the category of work it did.
    private static async Task<(Guid Connection, SyncTrigger? Trigger, SyncRunKind? Kind)[]> TurnsAsync(ForgeTestFixture fixture, Guid connectionId, int slices,
        bool scheduled = false)
    {
        var turns = new List<(Guid, SyncTrigger?, SyncRunKind?)>();
        for (var slice = 0; slice < slices; slice++)
        {
            Assert.Equal(JobResultKind.Completed, (await fixture.RunSyncSliceAsync(connectionId, scheduled)).Kind);
            await using var db = fixture.Identity.SystemDb();
            var served = await Connections(db).Where(x => x.SyncServedAt != null).OrderByDescending(x => x.SyncServedAt).FirstAsync(Ct);
            turns.Add((served.ForgeConnectionId, served.LastSyncTrigger, served.LastSyncSlice));
        }
        return [.. turns];
    }

    // Connections of two tenants on one GitHub App installation share its budget scope: while both have work their slices alternate,
    // and each slice writes only its own tenant's repositories.
    [Fact]
    public async Task Connections_of_two_tenants_in_one_budget_scope_take_turns()
    {
        await using var fixture = await CreateAsync();
        var other = fixture.Identity.OtherTenant;
        var first = await RuleAsync(fixture, "First");
        var second = await RuleAsync(fixture, "Second", other);
        await RequestAsync(fixture, first); await RequestAsync(fixture, second, tenant: other);
        var turns = await TurnsAsync(fixture, first.ForgeConnectionId, 6);
        Assert.Equal(new[] { first.ForgeConnectionId, second.ForgeConnectionId }.Order(), turns.Select(x => x.Connection).Distinct().Order());
        Assert.All(turns.Zip(turns.Skip(1)), x => Assert.NotEqual(x.First.Connection, x.Second.Connection));
        await fixture.SynchronizeAsync(first.ForgeConnectionId);
        await using (var db = fixture.Identity.TenantDb()) Assert.Equal(4, await db.Repositories.CountAsync(Ct));
        await using (var db = fixture.Identity.TenantDb(other)) Assert.Equal(4, await db.Repositories.CountAsync(Ct));
    }

    // Turns go to connections, least recently served first, whatever the trigger of their work: two connections with manual work do
    // not hold back a third with scheduled work.
    [Fact]
    public async Task Manual_work_of_some_connections_does_not_hold_back_scheduled_work_of_another()
    {
        await using var fixture = await CreateAsync();
        var a = await RuleAsync(fixture, "A"); var b = await RuleAsync(fixture, "B"); var c = await RuleAsync(fixture, "C");
        await RequestAsync(fixture, a); await RequestAsync(fixture, b);
        // Only C's discovery schedule is due.
        await using (var db = fixture.Identity.TenantDb())
        {
            await db.ForgeConnections.ExecuteUpdateAsync(x => x.SetProperty(f => f.ChangeCheckMinutes, (int?)null), Ct);
            await db.ForgeConnections.Where(x => x.ForgeConnectionId != c.ForgeConnectionId)
                .ExecuteUpdateAsync(x => x.SetProperty(f => f.DiscoveryMinutes, (int?)null), Ct);
        }
        var turns = await TurnsAsync(fixture, a.ForgeConnectionId, 6, scheduled: true);
        foreach (var connection in new[] { a, b, c }) Assert.Equal(2, turns.Count(x => x.Connection == connection.ForgeConnectionId));
        Assert.Equal(turns.Take(3), turns.Skip(3));
        Assert.All(turns, x => Assert.Equal(x.Connection == c.ForgeConnectionId ? SyncTrigger.Scheduled : SyncTrigger.Manual, x.Trigger));
    }

    // Within a connection, manual and scheduled work and discovery and change checks take turns, so a long manual check starves
    // neither a manual nor a scheduled discovery.
    [Fact]
    public async Task Categories_of_one_connections_work_take_turns()
    {
        await using var fixture = await CreateAsync();
        // Automatic indexing gives the discovered repositories builds, which makes them change-check candidates.
        var rule = await RuleAsync(fixture, "Forge", automatic: true);
        await fixture.DiscoverAsync(rule);
        await fixture.Gateway(false).InvokeAsync(new SaveDiscoveryRuleRequest { ForgeConnectionId = rule.ForgeConnectionId, Name = "Other" }, fixture.Identity.Authority, Ct);
        await using (var db = fixture.Identity.TenantDb())
            await db.ForgeConnections.ExecuteUpdateAsync(x => x.SetProperty(f => f.ChangeCheckMinutes, (int?)null)
                .SetProperty(f => f.ScheduledDiscoveryAt, DateTimeOffset.UtcNow.AddDays(-1)), Ct);
        await RequestAsync(fixture, rule, SourceSyncKind.ChangeCheck); await RequestAsync(fixture, rule);
        var turns = await TurnsAsync(fixture, rule.ForgeConnectionId, 6, scheduled: true);
        Assert.Equal([(SyncTrigger.Scheduled, SyncRunKind.Discovery), (SyncTrigger.Manual, SyncRunKind.Discovery), (SyncTrigger.Manual, SyncRunKind.ChangeCheck)],
            turns.Take(3).Select(x => (x.Trigger!.Value, x.Kind!.Value)).Order());
        Assert.Equal(turns.Take(3), turns.Skip(3));
    }

    // Below the reserve each connection's run is refused at its own first request of the bucket and waits until the reset; the scope
    // job writes no connection wait. With every run waiting the dispatcher enqueues nothing for the scope; a hard throttle holds it too.
    [Fact]
    public async Task A_low_bucket_makes_each_connections_run_wait_at_its_first_request()
    {
        await using var fixture = await CreateAsync();
        var first = await RuleAsync(fixture, "First"); var second = await RuleAsync(fixture, "Second");
        await RequestAsync(fixture, first); await RequestAsync(fixture, second);
        var reset = DateTimeOffset.UtcNow.AddMinutes(30);
        await using (var db = fixture.Identity.SystemDb())
        {
            var scope = await Connections(db).Select(x => x.BudgetScope).FirstAsync(Ct);
            db.ForgeThrottles.Add(new() { BudgetScope = scope, Bucket = "core", Remaining = 10, Limit = 5000, ResetAt = reset, ObservedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        var calls = fixture.ProviderCalls;
        var turns = await TurnsAsync(fixture, first.ForgeConnectionId, 2);
        Assert.Equal(new[] { first.ForgeConnectionId, second.ForgeConnectionId }.Order(), turns.Select(x => x.Connection).Order());
        // Each run sent only its App token request, which spends no allowance, before its listing was refused.
        Assert.Equal(calls + 2, fixture.ProviderCalls);
        await using (var db = fixture.Identity.TenantDb())
        {
            Assert.All(await db.DiscoveryRuns.ToArrayAsync(Ct), x => Assert.Equal(reset, x.NotBefore!.Value, TimeSpan.FromMilliseconds(1)));
            Assert.All(await db.ForgeConnections.ToArrayAsync(Ct), x => Assert.Null(x.SyncNotBefore));
        }
        await fixture.Jobs.ClearAsync(ForgeSync.Definition, Ct);
        Assert.Empty(await fixture.DispatchAsync());
        await using (var db = fixture.Identity.TenantDb())
            await db.DiscoveryRuns.ExecuteUpdateAsync(x => x.SetProperty(r => r.NotBefore, (DateTimeOffset?)null), Ct);
        await using (var db = fixture.Identity.SystemDb())
            await db.ForgeThrottles.ExecuteUpdateAsync(x => x.SetProperty(t => t.Remaining, 4000).SetProperty(t => t.BlockedUntil, DateTimeOffset.UtcNow.AddMinutes(5)), Ct);
        Assert.Empty(await fixture.DispatchAsync());
    }

    // A connection is served only in its current budget scope: after a credential change moved it, a turn chosen for the old scope
    // does nothing.
    [Fact]
    public async Task A_slice_runs_only_in_the_connections_current_scope()
    {
        await using var fixture = await CreateAsync();
        var rule = await RuleAsync(fixture, "Forge");
        await RequestAsync(fixture, rule);
        var calls = fixture.ProviderCalls;
        bool ran;
        await using (var job = await fixture.Jobs.HoldAsync(cancellationToken: Ct))
            ran = await fixture.WorkerDestination.InvokeSystemAsync(new RunForgeSyncSlice
            {
                TenantId = fixture.Identity.Tenant, ForgeConnectionId = rule.ForgeConnectionId, BudgetScope = "https://forge.example github-installation:1",
                Job = job.Run
            }, Ct);
        Assert.False(ran);
        Assert.Equal(calls, fixture.ProviderCalls);
        await using var db = fixture.Identity.TenantDb();
        Assert.Null((await db.ForgeConnections.SingleAsync(Ct)).SyncServedAt);
    }

    // A slice whose scope job was taken over commits nothing. The dispatcher leaves a scope's outstanding job as it is, so the scope keeps
    // one job.
    [Fact]
    public async Task A_taken_over_scope_job_cannot_commit_and_its_scope_keeps_one_job()
    {
        await using var fixture = await CreateAsync();
        var rule = await RuleAsync(fixture, "Forge");
        await RequestAsync(fixture, rule);
        IReadOnlyList<Corfedo.Testing.Execution.TestJob>? first = null, again = null;
        fixture.DuringPageCall = async () =>
        {
            fixture.DuringPageCall = null;
            first = await fixture.DispatchAsync();
            again = await fixture.DispatchAsync();
            await fixture.Jobs.LoseHoldsAsync(Ct);
        };
        await Assert.ThrowsAsync<LeaseLostException>(() => fixture.RunSyncSliceAsync(rule.ForgeConnectionId));
        Assert.Equal(Assert.Single(first!).Id, Assert.Single(again!).Id);
        Assert.False(again![0].FollowUp);
        await using var db = fixture.Identity.TenantDb();
        Assert.Empty(await db.Repositories.ToArrayAsync(Ct));
        Assert.Equal(1, (await db.DiscoveryRuns.SingleAsync(Ct)).NextPage);
    }
}
