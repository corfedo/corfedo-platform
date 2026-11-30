using System.Data.Common;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Search;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Search.State;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;
using Corfedo.Testing.Changes;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Corfedo.Features.Tests.Search.Routing;

[Trait("Category", "Integration")]
public sealed class TenantAuthorizationStoreTests
{
    private const string RepositoryQuery = "Tenant authorization repositories";

    // Warm reads issue no commands. Credential rows leave the snapshot alone; access and actor rows refresh it once in the background on every replica.
    [Theory]
    [InlineData(ChangeKind.SessionSecurity)]
    [InlineData(ChangeKind.ConnectionConfiguration)]
    [InlineData(ChangeKind.ActorSecurity)]
    [InlineData(ChangeKind.TenantAccess)]
    public async Task Product_revocation_refreshes_every_replica_once_and_credential_rows_are_ignored(ChangeKind kind)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var commands = new DatabaseCommandCapture();
        var (seenA, seenB) = (new RecordingSubscriber(), new RecordingSubscriber());
        var (a, firstFeed) = await StartAsync(fixture, null, seenA, commands);
        await using var first = firstFeed;
        var (b, secondFeed) = await StartAsync(fixture, null, seenB, commands);
        await using var second = secondFeed;
        var initialA = (await a.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken))!;
        var initialB = (await b.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken))!;
        Assert.Equal(2, Builds(commands));
        commands.Reset();
        Assert.Same(initialA, await a.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken));
        Assert.Same(initialB, await b.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken));
        initialA.Evaluate(fixture.Authority, RepositoryPermissions.CodeRead);
        Assert.Empty(commands.Commands);
        await using (var db = kind == ChangeKind.TenantAccess ? fixture.TenantDb() : fixture.SystemDb())
        {
            switch (kind)
            {
                case ChangeKind.SessionSecurity:
                    (await db.AuthenticationSessions.SingleAsync(x => x.SessionId == fixture.Session, TestContext.Current.CancellationToken)).RevokedAt = DateTimeOffset.UtcNow;
                    break;
                case ChangeKind.ActorSecurity:
                    (await db.Actors.SingleAsync(x => x.ActorId == fixture.Actor, TestContext.Current.CancellationToken)).State = ActorState.Disabled;
                    break;
                case ChangeKind.ConnectionConfiguration:
                    (await db.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == fixture.Connection, TestContext.Current.CancellationToken)).State =
                        SignInConnectionState.Disabled;
                    break;
                case ChangeKind.TenantAccess:
                    (await db.Memberships.SingleAsync(x => x.ActorId == fixture.Actor, TestContext.Current.CancellationToken)).State = MembershipState.Suspended;
                    (await db.TenantAccessStates.SingleAsync(TestContext.Current.CancellationToken)).Revision++;
                    break;
            }
            ChangeFeed.Record(db, kind, kind == ChangeKind.TenantAccess ? fixture.Tenant : null,
                kind switch
                {
                    ChangeKind.SessionSecurity => fixture.Session.ToString(), ChangeKind.ActorSecurity => fixture.Actor.ToString(),
                    ChangeKind.ConnectionConfiguration => fixture.Connection.ToString(), _ => null
                }, 999);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await Eventual.UntilAsync(() => Task.FromResult(seenA.Rows.Any(x => x.Kind == kind && x.Revision == 999)
            && seenB.Rows.Any(x => x.Kind == kind && x.Revision == 999)), "change-feed delivery on both replicas");
        if (kind is ChangeKind.SessionSecurity or ChangeKind.ConnectionConfiguration)
        {
            Assert.Same(initialA, await a.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken));
            Assert.Same(initialB, await b.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken));
            Assert.Empty(commands.Commands);
            return;
        }
        // The refresh runs without a request.
        await Eventual.UntilAsync(() => Task.FromResult(Builds(commands) == 2), "background refresh on both replicas");
        foreach (var store in new[] { a, b })
        {
            var current = (await store.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken))!;
            Assert.Equal(FailureCode.PermissionDenied, Assert.Throws<OperationFailure>(() => current.Evaluate(fixture.Authority, RepositoryPermissions.CodeRead)).Code);
        }
        Assert.Equal(2, Builds(commands));
    }

    // While a refresh is held, many actors asking after the change wait for that one refresh; none is refused and none reads the database itself.
    [Fact]
    public async Task Concurrent_actors_after_a_change_share_one_refresh_without_refusal()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var actors = await AddMembersAsync(fixture, 200);
        using var barrier = new RefreshBarrier(); var commands = new DatabaseCommandCapture();
        var seen = new RecordingSubscriber();
        var (store, feed) = await StartAsync(fixture, new() { LoadSlots = 1 }, seen, barrier, commands);
        await using var replica = feed;
        await store.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken);
        barrier.Arm(); commands.Reset();
        var revision = await ChangeAccessAsync(fixture, async db => (await db.Memberships.SingleAsync(x => x.ActorId == actors[0])).Role = MembershipRole.Member);
        await Eventual.UntilAsync(() => Task.FromResult(seen.Rows.Any(x => x.Kind == ChangeKind.TenantAccess && x.Revision == revision)), "access change applied");
        await barrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var requests = actors.Select(actor => Task.Run(async () => (await store.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken))!
            .Evaluate(fixture.Authority with { ActorId = actor }, RepositoryPermissions.MetadataRead).Product.AccessRevision)).ToArray();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(requests, x => x.IsCompleted);
        barrier.Continue.TrySetResult();
        Assert.All(await Task.WhenAll(requests), x => Assert.Equal(revision, x));
        Assert.Equal(1, Builds(commands));
    }

    // A request arriving after a reduction waits for the refresh instead of answering from the old snapshot, and fails unavailable when the wait exceeds its bound.
    [Fact]
    public async Task Access_reduction_waits_for_the_new_snapshot()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var repository = await CatalogTestData.AddRepositoryAsync(fixture);
        await ChangeAccessAsync(fixture, db => { db.RepositoryActorGrants.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.Actor, RepositoryId = repository }); return Task.CompletedTask; });
        using var barrier = new RefreshBarrier();
        var seen = new RecordingSubscriber();
        var (store, feed) = await StartAsync(fixture, Timeouts(2), seen, barrier);
        await using var replica = feed;
        Assert.Equal([repository], await AllowedAsync(store, fixture));
        barrier.Arm();
        var revision = await ChangeAccessAsync(fixture, async db => db.Remove(await db.RepositoryActorGrants.SingleAsync()));
        await Eventual.UntilAsync(() => Task.FromResult(seen.Rows.Any(x => x.Kind == ChangeKind.TenantAccess && x.Revision == revision)), "access change applied");
        var waiting = AllowedAsync(store, fixture);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);
        barrier.Continue.TrySetResult();
        Assert.Empty(await waiting);
        barrier.Arm();
        await ChangeAccessAsync(fixture, db => { db.RepositoryActorGrants.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.Actor, RepositoryId = repository }); return Task.CompletedTask; });
        await barrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => AllowedAsync(store, fixture))).Code);
        barrier.Continue.TrySetResult();
        // A request joining the held build as it times out shares its failure; the next one rebuilds.
        await Eventual.UntilAsync(async () => await RecoversAsync(() => AllowedAsync(store, fixture)) is [var id] && id == repository, "recovered snapshot");
    }

    // A build that read the old state finishes after a change; the store keeps rebuilding until a snapshot reflects every applied change.
    [Fact]
    public async Task Delayed_build_cannot_satisfy_requests_after_a_change()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await CatalogTestData.AddRepositoryAsync(fixture);
        using var barrier = new RefreshBarrier(executed: true); barrier.Arm();
        var seen = new RecordingSubscriber();
        var (store, feed) = await StartAsync(fixture, null, seen, barrier);
        await using var replica = feed;
        var old = store.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken).AsTask();
        await barrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var before = seen.Rows.Count;
        await using (var db = fixture.TenantDb())
        { (await db.Repositories.SingleAsync(TestContext.Current.CancellationToken)).CurrentName = "current/name"; await db.SaveAuthorityAsync(); }
        await Eventual.UntilAsync(() => Task.FromResult(seen.Rows.Count > before), "catalogue change applied");
        var latest = store.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken).AsTask();
        barrier.Continue.TrySetResult();
        // The first request arrived before the change, so the old build answers it.
        Assert.Equal("corfedo/42", Name((await old)!, fixture));
        Assert.Equal("current/name", Name((await latest)!, fixture));
        Assert.Same(await latest, await store.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken));
    }

    // A cancelled waiter leaves the shared build running; a failed build is not cached; a reload drops every snapshot.
    [Fact]
    public async Task Cancellation_failure_and_reload_leave_no_poisoned_snapshot()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await CatalogTestData.AddRepositoryAsync(fixture);
        using var barrier = new RefreshBarrier(); barrier.Arm(); var commands = new DatabaseCommandCapture();
        var store = Store(fixture, FeedClocks.Fresh(new() { Staleness = TimeSpan.FromMinutes(5) }), Timeouts(1), barrier, commands);
        using (var cancel = new CancellationTokenSource())
        {
            var cancelled = store.GetAsync(fixture.Tenant, cancel.Token).AsTask();
            await barrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        }
        // The held build exceeds its own time limit; the next request starts a new one.
        Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => store.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken).AsTask())).Code);
        barrier.Continue.TrySetResult();
        await Eventual.UntilAsync(async () => await RecoversAsync(async () => (await store.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken))!) is not null,
            "recovered snapshot");
        var loaded = (await store.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken))!;
        Assert.Single(loaded.RepositoryIds);
        commands.Reset();
        Assert.Same(loaded, await store.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken));
        Assert.Empty(commands.Commands);
        await store.ReloadAsync(TestContext.Current.CancellationToken);
        Assert.NotSame(loaded, await store.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken));
        Assert.Equal(1, Builds(commands));
    }

    // Protected reads fail closed while the feed is stale and recover without a restart.
    [Fact]
    public async Task Protected_scope_lookup_fails_closed_on_stale_feed_and_recovers_without_restart()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await CatalogTestData.AddRepositoryAsync(fixture);
        await using var fault = new PostgresTcpFault(await fixture.Database.CreateRuntimeConnectionAsync());
        await using var gateway = await AccessTransport.StartAsync(fixture, TestOperations.Register, connectionOverride: fault.ConnectionString,
            configuration: new Dictionary<string, string?> { ["ChangeFeed:PollInterval"] = "00:00:00.100", ["ChangeFeed:Staleness"] = "00:00:01" });
        var search = gateway.LocalCatalog;
        var request = new LookupScopeNamesRequest { Prefix = "corfedo", Target = ScopeNameTarget.Repositories };
        Assert.Single((await search.InvokeAsync(request, fixture.Authority, TestContext.Current.CancellationToken)).Matches);
        var clock = gateway.Services.GetRequiredService<ChangeFeedClock>();
        fault.Cut();
        await Eventual.UntilAsync(() => Task.FromResult(!clock.IsFresh), "stale Gateway");
        Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(async () => await search.InvokeAsync(request, fixture.Authority, TestContext.Current.CancellationToken))).Code);
        fault.Restore();
        await Eventual.UntilAsync(() => Task.FromResult(clock.IsFresh), "recovered Gateway");
        Assert.Single((await search.InvokeAsync(request, fixture.Authority, TestContext.Current.CancellationToken)).Matches);
    }

    private static async Task<T?> RecoversAsync<T>(Func<Task<T>> read) where T : class
    {
        try { return await read(); }
        catch (OperationFailure error) when (error.Code == FailureCode.Unavailable) { return null; }
    }

    // Full and delta loads each read the tenant access revision first.
    private static int Builds(DatabaseCommandCapture commands) =>
        commands.Commands.Count(x => x.Contains("Tenant authorization access revision", StringComparison.Ordinal));

    private static string Name(TenantAuthorization snapshot, IdentityFixture fixture) =>
        Assert.Single(snapshot.Evaluate(fixture.Authority, RepositoryPermissions.CodeRead).Permissions.Names).Name;

    private static async Task<long[]> AllowedAsync(SnapshotStore<Guid, TenantAuthorization> store, IdentityFixture fixture) =>
        (await store.GetAsync(fixture.Tenant, TestContext.Current.CancellationToken))!.Evaluate(fixture.Authority, RepositoryPermissions.CodeRead)
            .Permissions.RepositoryIds.ToArray();

    // Commits an access change with its tenant access row and returns the new access revision.
    private static async Task<long> ChangeAccessAsync(IdentityFixture fixture, Func<CorfedoDbContext, Task> change)
    {
        await using var db = fixture.TenantDb();
        await change(db);
        var access = await db.TenantAccessStates.SingleAsync();
        access.Revision++;
        await db.SaveAuthorityAsync();
        return access.Revision;
    }

    private static async Task<Guid[]> AddMembersAsync(IdentityFixture fixture, int count)
    {
        var actors = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        await using (var db = fixture.SystemDb())
        {
            db.AddRange(actors.Select(actor => new Actor { ActorId = actor }));
            await db.SaveChangesAsync();
        }
        await using var tenant = fixture.TenantDb();
        tenant.AddRange(actors.Select(actor => new TenantMembership { TenantId = fixture.Tenant, ActorId = actor, Role = MembershipRole.Administrator }));
        await tenant.SaveChangesAsync();
        return actors;
    }

    private static SnapshotStore<Guid, TenantAuthorization> Store(IdentityFixture fixture, ChangeFeedClock clock, SnapshotStoreOptions? options,
        params IInterceptor[] interceptors) =>
        new(TenantAuthorizationSource.Name, TenantAuthorizationSource.Kinds, new TenantAuthorizationSource(new(new DbContextOptionsBuilder<CorfedoDbContext>(ProductDatabaseOptions.Create(fixture.Database.ConnectionString))
            .AddInterceptors(interceptors).Options), NullLogger<TenantAuthorizationSource>.Instance), options ?? new(), clock, TimeProvider.System, NullLogger<SnapshotStore<Guid, TenantAuthorization>>.Instance);

    // A store following its own change-feed replica, as one Gateway replica runs it.
    private static async Task<(SnapshotStore<Guid, TenantAuthorization> Store, ChangeFeedReplica Feed)> StartAsync(IdentityFixture fixture,
        SnapshotStoreOptions? options, RecordingSubscriber seen, params IInterceptor[] interceptors)
    {
        SnapshotStore<Guid, TenantAuthorization> store = null!;
        var feed = await ChangeFeedReplica.StartAsync(fixture.Database.ConnectionString, new ChangeFeedOptions { PollInterval = TimeSpan.FromMilliseconds(50) },
            clock => [store = Store(fixture, clock, options, interceptors), seen]);
        return (store, feed);
    }

    // A request waits, and a load runs, at most this long.
    private static SnapshotStoreOptions Timeouts(int seconds) => new() { WaitTimeout = TimeSpan.FromSeconds(seconds), LoadTimeout = TimeSpan.FromSeconds(seconds) };

    // Holds the next armed repository query, before it runs or, with executed, after its transaction snapshot exists.
    private sealed class RefreshBarrier(bool executed = false) : DbCommandInterceptor, IDisposable
    {
        private int _armed;
        public TaskCompletionSource Entered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Arm()
        {
            Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _armed, 1);
        }
        public void Dispose() => Continue.TrySetResult();
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!executed) await HoldAsync(command, cancellationToken);
            return result;
        }
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData data, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (executed) await HoldAsync(command, cancellationToken);
            return result;
        }
        private async Task HoldAsync(DbCommand command, CancellationToken cancellationToken)
        {
            if (!command.CommandText.Contains(RepositoryQuery, StringComparison.Ordinal) || Interlocked.Exchange(ref _armed, 0) == 0) return;
            var (entered, release) = (Entered, Continue);
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        }
    }
}
