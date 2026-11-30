using System.Data.Common;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Search.State;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Changes;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Corfedo.Features.Tests.Search.Routing;

// Feed rows reach the store through Apply, one tick per group of whole transactions, as the listener delivers them.
[Trait("Category", "Integration")]
public sealed class TenantAuthorizationDeltaTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Each compiled subject query returns exactly the full load's rows for the requested subjects, for all and for some subjects.
    [Fact]
    public async Task Compiled_subject_queries_equal_the_full_load_rows()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var world = await World.CreateAsync(fixture, new Random(7));
        for (var i = 0; i < 60; i++) await world.StepAsync();
        var covered = Guid.NewGuid();
        await ChangeAsync(fixture, [], async db =>
        {
            db.SavedRepositoryContexts.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.Actor, ContextId = covered, Name = "covered" });
            await db.SaveAuthorityAsync();
            db.SavedContextRepositories.Add(new() { TenantId = fixture.Tenant, ContextId = covered, RepositoryId = world.Repositories[0] });
        });
        world.Contexts.Add(covered, fixture.Actor);
        var foreign = await world.AddOtherTenantRowsAsync();
        var factory = Factory(fixture);
        var rows = (await new TenantAuthorizationSource(factory, NullLogger<TenantAuthorizationSource>.Instance)
            .LoadAsync(fixture.Tenant, long.MaxValue, Ct))!.Rows;
        var random = new Random(11);
        foreach (var all in new[] { true, false })
        {
            T[] Pick<T>(IEnumerable<T> ids, params T[] extra) => [.. ids.Where(_ => all || random.Next(2) == 0), .. extra];
            long[] repositories = Pick(world.Repositories, foreign.Repository, long.MaxValue);
            Guid[] actors = Pick(world.Actors, foreign.Actor, Guid.NewGuid()), groups = Pick(world.Groups, foreign.Group, Guid.NewGuid()),
                contexts = Pick(world.Contexts.Keys, foreign.Context, Guid.NewGuid());
            await using var db = factory.ForTenant(fixture.Tenant);
            Assert.Equal(rows.Repositories.Where(x => repositories.Contains(x.RepositoryId)),
                await ReadAsync(TenantAuthorizationSource.RepositoriesOf(db, fixture.Tenant, repositories)));
            Assert.Equal(rows.Actors.Where(x => actors.Contains(x.ActorId)).OrderBy(x => x.ActorId),
                (await ReadAsync(ProductAccessQueries.MembersOf(db, fixture.Tenant, actors))).OrderBy(x => x.ActorId));
            Assert.Equal(rows.Members.Where(actors.Contains).Order(), (await ReadAsync(TenantAuthorizationSource.MembershipsOf(db, fixture.Tenant, actors))).Order());
            Assert.Equal(Sorted(rows.ActorGrants.Where(x => actors.Contains(x.Principal))),
                Sorted(await ReadAsync(TenantAuthorizationSource.ActorGrantsOf(db, fixture.Tenant, actors))));
            Assert.Equal(Sorted(rows.GroupGrants.Where(x => groups.Contains(x.Principal))),
                Sorted(await ReadAsync(TenantAuthorizationSource.GroupGrantsOf(db, fixture.Tenant, groups))));
            Assert.Equal(Sorted(rows.GroupMembers.Where(x => actors.Contains(x.ActorId))),
                Sorted(await ReadAsync(TenantAuthorizationSource.GroupMembersOfActors(db, fixture.Tenant, actors))));
            Assert.Equal(Sorted(rows.GroupMembers.Where(x => groups.Contains(x.GroupId))),
                Sorted(await ReadAsync(TenantAuthorizationSource.GroupMembersOfGroups(db, fixture.Tenant, groups))));
            Assert.Equal(Sorted(rows.Contexts.Where(x => x.ActorId is { } owner && actors.Contains(owner))),
                Sorted(await ReadAsync(TenantAuthorizationSource.ContextsOfActors(db, fixture.Tenant, actors))));
            Assert.Equal(Sorted(rows.Contexts.Where(x => contexts.Contains(x.ContextId))),
                Sorted(await ReadAsync(TenantAuthorizationSource.ContextsOf(db, fixture.Tenant, contexts))));
        }
        // The world covers the row kinds the comparison relies on.
        Assert.Contains(rows.Actors, x => x.TenantPermissions != 0 && x.RepositoryPermissions != 0);
        Assert.NotEmpty(rows.GroupGrants); Assert.NotEmpty(rows.GroupMembers); Assert.NotEmpty(rows.ActorGrants);
        Assert.Contains(rows.Contexts, x => x.RepositoryId is null); Assert.Contains(rows.Contexts, x => x.RepositoryId is not null);
        Assert.Contains(rows.Contexts, x => x.ActorId is null); Assert.Contains(rows.Contexts, x => x.ActorId is not null);
        Assert.True(rows.Members.Count > rows.Actors.Count);
    }

    // Random authority changes, committed as their writers commit them and delivered in random groupings of whole transactions,
    // leave a delta-built value equal to a full load after every delivery; no refresh after the first load reads the tenant in full.
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task Delta_refreshes_equal_a_full_load_under_random_changes(int seed)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var random = new Random(seed);
        var world = await World.CreateAsync(fixture, random);
        for (var i = 0; i < 20; i++) await world.StepAsync();
        var (store, source) = Store(fixture, new() { WaitTimeout = TimeSpan.FromSeconds(30), LoadTimeout = TimeSpan.FromSeconds(30) });
        var feed = await Feed.StartAsync(fixture);
        await GetAsync(store, fixture);
        var compared = 0;
        for (var step = 0; step < 80; step++)
        {
            await world.StepAsync();
            await feed.CollectAsync();
            if (feed.Pending < 6 && random.Next(3) != 0 && step < 79) continue;
            foreach (var tick in feed.Split(random)) store.Apply(tick);
            var full = (await source.Inner.LoadAsync(fixture.Tenant, long.MaxValue, Ct))!;
            AssertEquivalent(full, await GetAsync(store, fixture), world.Actors.Append(Guid.NewGuid()), fixture.Authority);
            compared++;
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"Compared {compared} values; {source.Deltas} deltas, {source.Waits} waits, {source.Loads} loads.");
        Assert.Equal(1, source.Loads);
        Assert.True(source.Deltas >= compared, $"{source.Deltas} deltas for {compared} comparisons");
        // Deliveries split between transactions make deltas read past the applied rows and wait for the rest.
        Assert.True(source.Waits > 0);
    }

    // One transaction suspends a member and grants it a repository. A delta for the member's earlier change reads after that
    // commit while its rows are withheld: it installs nothing, and the request waiting for it never sees the member active with the
    // grant. With the rows delivered the delta installs; a gap that persists past the wait deadline loads the tenant in full.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Delta_waits_for_every_row_of_the_revisions_it_read(bool persistentGap)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var repository = await CatalogTestData.AddRepositoryAsync(fixture);
        var member = await AddMemberAsync(fixture);
        var deadline = persistentGap ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(30);
        var (store, source) = Store(fixture, new() { WaitTimeout = deadline, LoadTimeout = TimeSpan.FromSeconds(30) });
        var feed = await Feed.StartAsync(fixture);
        var caller = fixture.Authority with { ActorId = member };
        Assert.Empty((await GetAsync(store, fixture)).Evaluate(caller, RepositoryPermissions.CodeRead).Permissions.RepositoryIds);
        await ChangeAsync(fixture, [(ChangeKind.MemberAccess, member)], async db => (await db.Memberships.SingleAsync(x => x.ActorId == member, Ct)).Role = MembershipRole.Administrator);
        await feed.CollectAsync();
        var earlier = feed.Take(1);
        await ChangeAsync(fixture, [(ChangeKind.MemberAccess, member)], async db =>
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == member, Ct)).State = MembershipState.Suspended;
            db.RepositoryActorGrants.Add(new() { TenantId = fixture.Tenant, ActorId = member, RepositoryId = repository, Role = RepositoryRole.Admin });
        });
        await feed.CollectAsync();
        store.Apply(earlier);
        if (persistentGap)
        {
            // Ticks retry the waiting refresh until the deadline, then load in full.
            await Ticking(store, () => Volatile.Read(ref source.Loads) == 2);
            Assert.Equal(0, source.Deltas);
            AssertDenied((await GetAsync(store, fixture)), caller);
            store.Apply(feed.Take(1));
            AssertDenied(await GetAsync(store, fixture), caller);
            Assert.Equal(1, source.Deltas);
            return;
        }
        var waiting = store.GetAsync(fixture.Tenant, Ct).AsTask();
        await Ticking(store, () => source.Waits >= 3);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(0, source.Deltas);
        store.Apply(feed.Take(1));
        AssertDenied((await waiting)!, caller);
        Assert.Equal((1, 1), (source.Loads, source.Deltas));
    }

    private static void AssertDenied(TenantAuthorization value, InvocationAuthority caller) =>
        Assert.Equal(FailureCode.PermissionDenied, Assert.Throws<OperationFailure>(() => value.Evaluate(caller, RepositoryPermissions.MetadataRead)).Code);

    // Equal tables, revisions and members, and equal results of Evaluate and List for every actor and permission combination.
    private static void AssertEquivalent(TenantAuthorization expected, TenantAuthorization actual, IEnumerable<Guid> actors, InvocationAuthority authority)
    {
        Assert.Equal(expected.TenantId, actual.TenantId);
        Assert.Equal(expected.RepositoryIds, actual.RepositoryIds);
        Assert.Equal(expected.Repositories, actual.Repositories);
        Assert.Equal(expected.Members.Order(), actual.Members.Order());
        Assert.Equal(expected.CatalogueRevision, actual.CatalogueRevision);
        Assert.Equal(expected.AccessRevision, actual.AccessRevision);
        var middle = expected.RepositoryIds.Count > 0 ? expected.RepositoryIds[expected.RepositoryIds.Count / 2] : 0;
        foreach (var actor in actors)
        {
            var caller = authority with { ActorId = actor };
            for (var bits = 0UL; bits < 1UL << 9; bits++)
            {
                var required = (RepositoryPermissions)bits;
                Assert.Equal(Evaluated(expected, caller, required), Evaluated(actual, caller, required));
                Assert.Equal(Listed(expected, caller, required, null), Listed(actual, caller, required, null));
                Assert.Equal(Listed(expected, caller, required, middle), Listed(actual, caller, required, middle));
            }
        }

        static string Evaluated(TenantAuthorization value, InvocationAuthority caller, RepositoryPermissions required)
        {
            try
            {
                var (product, permitted) = value.Evaluate(caller, required);
                Assert.Equal(value.AccessRevision, product.AccessRevision);
                return $"{product with { AccessRevision = 0 }} | {string.Join(',', permitted.RepositoryIds)} | {string.Join(',', permitted.Names)} | "
                    + string.Join(',', permitted.Contexts.Select(x => $"{x.ContextId}:{x.Name}:{x.Owner}:{x.Revision}:{string.Join(';', x.RepositoryIds)}"));
            }
            catch (OperationFailure error) { return error.Code.ToString(); }
        }

        static string Listed(TenantAuthorization value, InvocationAuthority caller, RepositoryPermissions required, long? after)
        {
            try
            {
                var (product, repositories) = value.List(caller, required, after);
                return $"{product with { AccessRevision = 0 }} | {string.Join(',', repositories)}";
            }
            catch (OperationFailure error) { return error.Code.ToString(); }
        }
    }

    // The access revision of the last committed row that refreshes tenant authorization.
    private static IEnumerable<string> Sorted<T>(IEnumerable<T> rows) => rows.Select(x => x!.ToString()!).Order(StringComparer.Ordinal);

    private static async Task<T[]> ReadAsync<T>(IAsyncEnumerable<T> rows)
    {
        var list = new List<T>();
        await foreach (var row in rows.WithCancellation(Ct)) list.Add(row);
        return [.. list];
    }

    // Requests the value while the feed keeps ticking without rows, as the listener does between changes.
    private static async Task<TenantAuthorization> GetAsync(SnapshotStore<Guid, TenantAuthorization> store, IdentityFixture fixture)
    {
        var request = store.GetAsync(fixture.Tenant, Ct).AsTask();
        await Ticking(store, () => request.IsCompleted);
        return (await request)!;
    }

    private static async Task Ticking(SnapshotStore<Guid, TenantAuthorization> store, Func<bool> done)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (!done())
        {
            store.Apply(new() { DatabaseNow = DateTimeOffset.UtcNow, Rows = [] });
            await Task.Delay(20, timeout.Token);
        }
    }

    // Commits a change, with the tenant access revision advanced and a row per access subject as access writers record them.
    // The change may add subjects; without any it advances no revision.
    private static async Task ChangeAsync(IdentityFixture fixture, List<(ChangeKind Kind, Guid Key)> subjects, Func<CorfedoDbContext, Task> change)
    {
        await using var db = fixture.TenantDb();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await change(db);
        await db.SaveAuthorityAsync();
        if (subjects.Count > 0)
        {
            var access = await db.TenantAccessStates.SingleAsync(Ct);
            access.Revision++;
            foreach (var (kind, key) in subjects.Distinct()) ChangeFeed.Record(db, kind, fixture.Tenant, key, access.Revision);
            await db.SaveChangesAsync(Ct);
        }
        await transaction.CommitAsync(Ct);
    }

    private static async Task<Guid> AddMemberAsync(IdentityFixture fixture, ActorKind kind = ActorKind.User)
    {
        var actor = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            db.Add(new Actor { ActorId = actor, Kind = kind });
            await db.SaveChangesAsync(Ct);
        }
        await ChangeAsync(fixture, [(ChangeKind.MemberAccess, actor)], db =>
        {
            db.Memberships.Add(new() { TenantId = fixture.Tenant, ActorId = actor });
            return Task.CompletedTask;
        });
        return actor;
    }

    private static ReadContextFactory Factory(IdentityFixture fixture, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<CorfedoDbContext>(ProductDatabaseOptions.Create(fixture.Database.ConnectionString)).AddInterceptors(interceptors).Options);

    private static (SnapshotStore<Guid, TenantAuthorization> Store, CountingSource Source) Store(IdentityFixture fixture, SnapshotStoreOptions? options,
        params IInterceptor[] interceptors)
    {
        var source = new CountingSource(new(Factory(fixture, interceptors), NullLogger<TenantAuthorizationSource>.Instance));
        return (new(CountingSource.Name, CountingSource.Kinds, source, options ?? new(), FeedClocks.Fresh(new() { Staleness = TimeSpan.FromMinutes(5) }), TimeProvider.System,
            NullLogger<SnapshotStore<Guid, TenantAuthorization>>.Instance), source);
    }

    // Committed change-feed rows not yet delivered to the store, grouped by transaction in commit order.
    private sealed class Feed
    {
        private readonly IdentityFixture _fixture;
        private readonly List<ChangeFeedRow[]> _pending = [];
        private long _last;

        private Feed(IdentityFixture fixture) => _fixture = fixture;

        public int Pending => _pending.Count;

        // Starts after the rows committed so far, which the first load reads.
        public static async Task<Feed> StartAsync(IdentityFixture fixture)
        {
            var feed = new Feed(fixture);
            await feed.CollectAsync();
            feed._pending.Clear();
            return feed;
        }

        public async Task CollectAsync()
        {
            await using var db = _fixture.SystemDb();
            var rows = await db.ChangeFeed.Where(x => x.Id > _last).OrderBy(x => x.Id).ToArrayAsync(Ct);
            foreach (var transaction in rows.GroupBy(x => x.TransactionId).OrderBy(x => x.Min(row => row.Id)))
                _pending.Add([.. transaction.OrderBy(x => x.Id).Select(x => new ChangeFeedRow { Kind = x.Kind, TenantId = x.TenantId, Key = x.Key, Revision = x.Revision })]);
            if (rows.Length > 0) _last = rows[^1].Id;
        }

        // The next pending transactions as one tick.
        public ChangeFeedTick Take(int transactions)
        {
            var rows = _pending.Take(transactions).SelectMany(x => x).ToArray();
            _pending.RemoveRange(0, Math.Min(transactions, _pending.Count));
            return Tick(rows);
        }

        // Every pending transaction, in order, split into ticks at random transaction boundaries, with some empty ticks between.
        public IEnumerable<ChangeFeedTick> Split(Random random)
        {
            var ticks = new List<ChangeFeedTick>();
            while (_pending.Count > 0)
            {
                ticks.Add(Take(1 + random.Next(Math.Min(3, _pending.Count))));
                if (random.Next(4) == 0) ticks.Add(Tick([]));
            }
            return ticks;
        }

        private static ChangeFeedTick Tick(ChangeFeedRow[] rows) => new() { DatabaseNow = DateTimeOffset.UtcNow, Rows = rows };
    }

    // Records which refreshes ran as deltas, waited for rows or fell back to a full load.
    private sealed class CountingSource(TenantAuthorizationSource inner) : ISnapshotSource<Guid, TenantAuthorization>
    {
        public int Loads;
        public int Deltas;
        public int Waits;
        public TenantAuthorizationSource Inner => inner;
        public static string Name => TenantAuthorizationSource.Name;
        public static IReadOnlySet<ChangeKind> Kinds => TenantAuthorizationSource.Kinds;
        public Task<TenantAuthorization?> LoadAsync(Guid key, long maximumBytes, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Loads);
            return inner.LoadAsync(key, maximumBytes, cancellationToken);
        }
        public long Size(TenantAuthorization value) => inner.Size(value);
        public void Tags(Guid key, TenantAuthorization value, ICollection<SnapshotTag> tags) => inner.Tags(key, value, tags);
        public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags) => inner.Changed(row, tags);
        public bool MayAffectLoading(Guid key, ChangeFeedRow row) => inner.MayAffectLoading(key, row);
        public async Task<SnapshotRefresh<TenantAuthorization>?> RefreshAsync(Guid key, TenantAuthorization current, IReadOnlyList<ChangeFeedRow> rows,
            CancellationToken cancellationToken)
        {
            var refresh = await inner.RefreshAsync(key, current, rows, cancellationToken);
            if (refresh is { Pending: true }) Interlocked.Increment(ref Waits);
            else if (refresh is not null) Interlocked.Increment(ref Deltas);
            return refresh;
        }
    }

    // Fails, or holds, the next refresh at its first command once armed.
    private sealed class RefreshFault : DbCommandInterceptor, IDisposable
    {
        private int _mode;
        public bool Failed { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Arm() => Volatile.Write(ref _mode, 1);
        public void Hold() => Volatile.Write(ref _mode, 2);
        public void Dispose() => Continue.TrySetResult();
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("Tenant authorization access revision", StringComparison.Ordinal)) return result;
            switch (Interlocked.Exchange(ref _mode, 0))
            {
                case 1:
                    Failed = true;
                    throw new InvalidOperationException("Injected delta failure.");
                case 2:
                    Entered.TrySetResult();
                    await Continue.Task.WaitAsync(cancellationToken);
                    break;
            }
            return result;
        }
    }

    // Tenant authority rows changed at random through the same rows and announcements as their writers.
    private sealed class World
    {
        private readonly IdentityFixture _fixture;
        private readonly Random _random;
        private int _names;

        private World(IdentityFixture fixture, Random random) => (_fixture, _random) = (fixture, random);

        public List<long> Repositories { get; } = [];
        public HashSet<long> Deleting { get; } = [];
        public List<Guid> Actors { get; } = [];
        public List<Guid> Groups { get; } = [];
        public HashSet<Guid> DeletedGroups { get; } = [];
        // Saved contexts and their owners; null owns a workspace context.
        public Dictionary<Guid, Guid?> Contexts { get; } = [];

        // Ten repositories, the fixture's member and group, and six more members, two of them service accounts.
        public static async Task<World> CreateAsync(IdentityFixture fixture, Random random)
        {
            var world = new World(fixture, random);
            world.Actors.Add(fixture.Actor);
            world.Groups.Add(fixture.Group);
            await using (var db = fixture.TenantDb())
            {
                var repositories = Enumerable.Range(0, 10).Select(i => CatalogTestData.NewRepository(fixture.Tenant, "seed-" + i)).ToArray();
                db.AddRange(repositories);
                await db.SaveAuthorityAsync();
                world.Repositories.AddRange(repositories.Select(x => x.RepositoryId));
            }
            for (var i = 0; i < 6; i++) world.Actors.Add(await AddMemberAsync(fixture, i < 2 ? ActorKind.ServiceAccount : ActorKind.User));
            return world;
        }

        // One committed change: actor security alone, or one to three tenant changes in one transaction.
        public async Task StepAsync()
        {
            if (_random.Next(12) == 0)
            {
                await using var system = _fixture.SystemDb();
                var actor = await system.Actors.SingleAsync(x => x.ActorId == Pick(Actors), Ct);
                actor.State = actor.State == ActorState.Active ? ActorState.Disabled : ActorState.Active;
                actor.SecurityRevision++;
                ChangeFeed.Record(system, ChangeKind.ActorSecurity, null, actor.ActorId, actor.SecurityRevision);
                await system.SaveChangesAsync(Ct);
                return;
            }
            if (_random.Next(12) == 0)
            {
                Actors.Add(await AddMemberAsync(_fixture, _random.Next(3) == 0 ? ActorKind.ServiceAccount : ActorKind.User));
                return;
            }
            var subjects = new List<(ChangeKind Kind, Guid Key)>();
            await ChangeAsync(_fixture, subjects, async db =>
            {
                for (var count = 1 + _random.Next(3); count > 0; count--)
                {
                    await ChangeOneAsync(db, subjects);
                    await db.SaveAuthorityAsync();
                }
            });
        }

        private async Task ChangeOneAsync(CorfedoDbContext db, List<(ChangeKind Kind, Guid Key)> subjects)
        {
            var tenant = _fixture.Tenant;
            var actor = Pick(Actors);
            var live = Groups.Where(x => !DeletedGroups.Contains(x)).ToList();
            var active = Repositories.Where(x => !Deleting.Contains(x)).ToList();
            switch (_random.Next(15))
            {
                case 0:
                    var repository = CatalogTestData.NewRepository(tenant, "r-" + ++_names);
                    db.Add(repository);
                    await db.SaveAuthorityAsync();
                    Repositories.Add(repository.RepositoryId);
                    if (_random.Next(2) == 0)
                    {
                        db.RepositoryActorGrants.Add(new() { TenantId = tenant, ActorId = actor, RepositoryId = repository.RepositoryId, Role = PickRole() });
                        subjects.Add((ChangeKind.MemberAccess, actor));
                    }
                    break;
                case 1 when active.Count > 0:
                    var changed = await db.Repositories.SingleAsync(x => x.RepositoryId == Pick(active), Ct);
                    switch (_random.Next(5))
                    {
                        case 0: changed.CurrentName = "renamed/" + ++_names; break;
                        case 1: changed.Archived = !changed.Archived; break;
                        case 2: changed.Fork = !changed.Fork; break;
                        case 3: changed.IndexingEnabled = !changed.IndexingEnabled; break;
                        default: changed.Visibility = changed.Visibility == RepositoryVisibility.Private ? RepositoryVisibility.Public : RepositoryVisibility.Private; break;
                    }
                    break;
                case 2 when active.Count > 3:
                    var deleted = Pick(active);
                    (await db.Repositories.SingleAsync(x => x.RepositoryId == deleted, Ct)).Lifecycle = RepositoryLifecycle.Deleting;
                    Deleting.Add(deleted);
                    break;
                case 3:
                    var role = await db.Memberships.SingleAsync(x => x.ActorId == actor, Ct);
                    role.Role = role.Role == MembershipRole.Member ? MembershipRole.Administrator : MembershipRole.Member;
                    subjects.Add((ChangeKind.MemberAccess, actor));
                    break;
                case 4:
                    var state = await db.Memberships.SingleAsync(x => x.ActorId == actor, Ct);
                    state.State = state.State == MembershipState.Active ? MembershipState.Suspended : MembershipState.Active;
                    subjects.Add((ChangeKind.MemberAccess, actor));
                    break;
                case 5 or 6:
                    var (granted, grantRole) = (Pick(Repositories), PickRole());
                    var grant = await db.RepositoryActorGrants.SingleOrDefaultAsync(x => x.ActorId == actor && x.RepositoryId == granted && x.Role == grantRole, Ct);
                    if (grant is null) db.RepositoryActorGrants.Add(new() { TenantId = tenant, ActorId = actor, RepositoryId = granted, Role = grantRole });
                    else db.Remove(grant);
                    subjects.Add((ChangeKind.MemberAccess, actor));
                    break;
                case 7:
                    var tenantRole = (TenantRole)_random.Next(4);
                    var actorRole = await db.ActorGrants.SingleOrDefaultAsync(x => x.ActorId == actor && x.Role == tenantRole, Ct);
                    if (actorRole is null) db.ActorGrants.Add(new() { TenantId = tenant, ActorId = actor, Role = tenantRole });
                    else db.Remove(actorRole);
                    subjects.Add((ChangeKind.MemberAccess, actor));
                    break;
                case 8 when live.Count > 0:
                    var joined = Pick(live);
                    var membership = await db.GroupMembers.SingleOrDefaultAsync(x => x.ActorId == actor && x.GroupId == joined, Ct);
                    if (membership is null) db.GroupMembers.Add(new() { TenantId = tenant, GroupId = joined, ActorId = actor });
                    else db.Remove(membership);
                    subjects.Add((ChangeKind.MemberAccess, actor));
                    break;
                case 9 when live.Count > 0:
                    var (group, target, targetRole) = (Pick(live), Pick(Repositories), PickRole());
                    var groupGrant = await db.RepositoryGroupGrants.SingleOrDefaultAsync(x => x.GroupId == group && x.RepositoryId == target && x.Role == targetRole, Ct);
                    if (groupGrant is null) db.RepositoryGroupGrants.Add(new() { TenantId = tenant, GroupId = group, RepositoryId = target, Role = targetRole });
                    else db.Remove(groupGrant);
                    subjects.Add((ChangeKind.GroupAccess, group));
                    break;
                case 10 when live.Count > 0:
                    var roleGroup = Pick(live); var groupRole = (TenantRole)_random.Next(4);
                    var groupTenantGrant = await db.GroupGrants.SingleOrDefaultAsync(x => x.GroupId == roleGroup && x.Role == groupRole, Ct);
                    if (groupTenantGrant is null) db.GroupGrants.Add(new() { TenantId = tenant, GroupId = roleGroup, Role = groupRole });
                    else db.Remove(groupTenantGrant);
                    subjects.Add((ChangeKind.GroupAccess, roleGroup));
                    break;
                case 11:
                    if (live.Count > 2 && _random.Next(2) == 0)
                    {
                        var removed = Pick(live);
                        (await db.Groups.SingleAsync(x => x.GroupId == removed, Ct)).IsDeleted = true;
                        DeletedGroups.Add(removed);
                        subjects.Add((ChangeKind.GroupAccess, removed));
                    }
                    else
                    {
                        var created = Guid.NewGuid();
                        db.Groups.Add(new() { TenantId = tenant, GroupId = created, Name = "g-" + ++_names });
                        Groups.Add(created);
                        subjects.Add((ChangeKind.GroupAccess, created));
                    }
                    break;
                case 12 or 13:
                    await ChangeContextAsync(db, actor, active);
                    break;
                default:
                    // An announced member without a change reloads that member to the same rows.
                    subjects.Add((ChangeKind.MemberAccess, actor));
                    break;
            }
        }

        // The save records these changes as the catalogue's writers do (SaveAuthorityAsync).
        private async Task ChangeContextAsync(CorfedoDbContext db, Guid actor, List<long> active)
        {
            if (Contexts.Count == 0 || _random.Next(4) == 0)
            {
                var (created, owner) = (Guid.NewGuid(), _random.Next(3) == 0 ? (Guid?)null : actor);
                db.SavedRepositoryContexts.Add(new() { TenantId = _fixture.Tenant, ActorId = owner, ContextId = created, Name = "c-" + ++_names });
                Contexts.Add(created, owner);
                return;
            }
            var context = Pick(Contexts.Keys.ToList());
            switch (_random.Next(4))
            {
                case 0:
                    (await db.SavedRepositoryContexts.SingleAsync(x => x.ContextId == context, Ct)).Name = "c-" + ++_names;
                    break;
                case 1 when active.Count > 0:
                    var added = Pick(active);
                    if (!await db.SavedContextRepositories.AnyAsync(x => x.ContextId == context && x.RepositoryId == added, Ct))
                        db.SavedContextRepositories.Add(new() { TenantId = _fixture.Tenant, ContextId = context, RepositoryId = added });
                    break;
                case 2:
                    if (await db.SavedContextRepositories.FirstOrDefaultAsync(x => x.ContextId == context, Ct) is { } member) db.Remove(member);
                    break;
                default:
                    await db.SavedContextRepositories.Where(x => x.ContextId == context).ExecuteDeleteAsync(Ct);
                    db.Remove(await db.SavedRepositoryContexts.SingleAsync(x => x.ContextId == context, Ct));
                    Contexts.Remove(context);
                    break;
            }
        }

        // Rows of the other tenant that subject queries must not return.
        public async Task<(long Repository, Guid Actor, Guid Group, Guid Context)> AddOtherTenantRowsAsync()
        {
            var other = _fixture.OtherTenant;
            await using var db = _fixture.TenantDb(other);
            var repository = CatalogTestData.NewRepository(other, "foreign");
            var (group, context) = (Guid.NewGuid(), Guid.NewGuid());
            db.Add(repository);
            db.Groups.Add(new() { TenantId = other, GroupId = group, Name = "foreign" });
            await db.SaveAuthorityAsync();
            db.AddRange(new RepositoryActorGrant { TenantId = other, ActorId = _fixture.Actor, RepositoryId = repository.RepositoryId },
                new RepositoryGroupGrant { TenantId = other, GroupId = group, RepositoryId = repository.RepositoryId },
                new GroupMember { TenantId = other, GroupId = group, ActorId = _fixture.Actor },
                new TenantActorGrant { TenantId = other, ActorId = _fixture.Actor, Role = TenantRole.RepositoryReader },
                new SavedRepositoryContext { TenantId = other, ActorId = _fixture.Actor, ContextId = context, Name = "foreign" });
            await db.SaveAuthorityAsync();
            return (repository.RepositoryId, _fixture.Actor, group, context);
        }

        private T Pick<T>(IReadOnlyList<T> items) => items[_random.Next(items.Count)];
        private RepositoryRole PickRole() => (RepositoryRole)_random.Next(5);
    }
}
