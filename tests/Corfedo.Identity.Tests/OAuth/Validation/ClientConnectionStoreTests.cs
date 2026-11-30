using Corfedo.Identity.ApiKeys;
using System.Data.Common;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Entities.System;
using Corfedo.Identity.OAuth;
using Corfedo.Identity.OAuth.Validation;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;

namespace Corfedo.Identity.Tests.OAuth.Validation;

[Trait("Category", "Integration")]
public sealed class ClientConnectionStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Harness(IdentityFixture fixture, ChangeFeedReplica replica, SnapshotStore<Guid, StoredClientConnection> store,
        DatabaseCommandCapture commands) : IAsyncDisposable
    {
        public SnapshotStore<Guid, StoredClientConnection> Store => store;
        public DatabaseCommandCapture Commands => commands;
        public ChangeFeedClock Clock => replica.Clock;

        public static async Task<Harness> StartAsync(IdentityFixture fixture, SnapshotStoreOptions? options = null, ChangeFeedOptions? feed = null,
            Func<string, string>? listenerConnection = null, IInterceptor? interceptor = null)
        {
            // The resource role's restricted credential, as production API and MCP processes use it.
            var connection = await fixture.Database.CreateOAuthValidationConnectionAsync();
            // Lookups from the test's flow are requests; reloads the feed starts are background work.
            var commands = new DatabaseCommandCapture();
            commands.ScopeToRequests();
            var database = new DbContextOptionsBuilder<CorfedoDbContext>(ProductDatabaseOptions.Create(connection))
                .AddInterceptors(interceptor is null ? [commands] : [commands, interceptor]).Options;
            feed ??= new() { PollInterval = TimeSpan.FromMilliseconds(50) };
            SnapshotStore<Guid, StoredClientConnection> store = null!;
            var replica = await ChangeFeedReplica.StartAsync(listenerConnection?.Invoke(connection) ?? connection, feed, clock =>
                [store = new(ClientConnectionSource.Name, ClientConnectionSource.Kinds, new ClientConnectionSource(database), options ?? new(), clock, TimeProvider.System,
                    NullLogger<SnapshotStore<Guid, StoredClientConnection>>.Instance)]);
            return new(fixture, replica, store, commands);
        }

        // Waits until the feed has applied every change committed before the call.
        public async Task WaitForFeedAsync()
        {
            await using var db = fixture.SystemDb();
            var now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(Ct);
            await Eventual.UntilAsync(() => Task.FromResult(replica.Clock.AppliedThrough >= now), "committed feed application");
        }

        public ValueTask DisposeAsync() => replica.DisposeAsync();
    }

    // Holds the load at its second command, after the first has fixed its repeatable-read snapshot.
    private sealed class PausedLoad : DbCommandInterceptor
    {
        private int _commands;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _commands) == 2)
            {
                Reached.TrySetResult();
                await Release.Task;
            }
            return result;
        }
    }

    private static async Task<ClientConnectionSeed.Seeded> InteractiveAsync(IdentityFixture fixture)
    {
        await ClientConnectionSeed.RegisterAsync(fixture);
        return await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor, upstream: fixture.Connection);
    }

    private static async Task<ClientConnectionState> DatabaseFormAsync(IdentityFixture fixture, Guid authorization)
    {
        await using var db = fixture.SystemDb();
        return (await ClientConnectionAuthority.ReadAsync(db, authorization, new OAuthSettings().Human, new ApiKeyLimits(), DateTimeOffset.UtcNow, Ct))!;
    }

    private static ClientConnectionState StoreForm(StoredClientConnection stored)
    {
        return ClientConnectionAuthority.Evaluate(stored.Inputs, new OAuthSettings().Human, new ApiKeyLimits(), DateTimeOffset.UtcNow, productAccess: false);
    }

    [Theory]
    [InlineData("revocation", ClientConnectionDenial.Revoked)]
    [InlineData("connection", ClientConnectionDenial.Inactive)]
    [InlineData("client-policy", ClientConnectionDenial.ClientNotAllowed)]
    [InlineData("policy", ClientConnectionDenial.PolicyUnsatisfied)]
    [InlineData("upstream", ClientConnectionDenial.UpstreamUnavailable)]
    [InlineData("login-policy", ClientConnectionDenial.UpstreamUnavailable)]
    [InlineData("tenant-keys", ClientConnectionDenial.ApiKeysDisabled)]
    [InlineData("member-keys", ClientConnectionDenial.ApiKeysDisabled)]
    [InlineData("group", ClientConnectionDenial.GroupNotAllowed)]
    [InlineData("group-keys", ClientConnectionDenial.GroupNotAllowed)]
    public async Task Credential_changes_reload_within_one_feed_tick_and_deny_as_the_database_form_does(string change, ClientConnectionDenial denial)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var group = Guid.NewGuid();
        if (change.StartsWith("group", StringComparison.Ordinal))
        {
            // The API is open to one group, and the actor is its member until the change removes them.
            await using var db = fixture.SystemDb();
            db.Groups.Add(new Group { GroupId = group, TenantId = fixture.Tenant, Name = "Platform" });
            db.GroupMembers.Add(new GroupMember { TenantId = fixture.Tenant, GroupId = group, ActorId = fixture.Actor });
            db.ClientPolicies.Add(new() { TenantId = fixture.Tenant, ApiAccess = ChannelAccessMode.Groups });
            db.ClientPolicyGroups.Add(new() { TenantId = fixture.Tenant, Channel = ClientPolicyChannel.Api, GroupId = group });
            await db.SaveChangesAsync(Ct);
        }
        var seeded = change.EndsWith("-keys", StringComparison.Ordinal)
            ? await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor, kind: ClientConnectionKind.ApiKey)
            : await InteractiveAsync(fixture);
        await using var harness = await Harness.StartAsync(fixture);
        var before = (await harness.Store.GetAsync(seeded.AuthorizationId, Ct))!;
        Assert.True(StoreForm(before).IsCurrent);
        Assert.True((await DatabaseFormAsync(fixture, seeded.AuthorizationId)).IsCurrent);
        harness.Commands.Reset();
        Assert.Same(before, await harness.Store.GetAsync(seeded.AuthorizationId, Ct));
        Assert.Empty(harness.Commands.Commands);
        await using (var db = fixture.SystemDb())
        {
            // Each change records the row its production writer records.
            switch (change)
            {
                case "revocation":
                    (await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().SingleAsync(x => x.Id == seeded.AuthorizationId, Ct)).Status = "revoked";
                    ChangeFeed.Record(db, ChangeKind.ClientConnection, fixture.Tenant, seeded.ConnectionId, 2);
                    break;
                case "connection":
                    var connection = await db.ClientConnections.IgnoreQueryFilters().SingleAsync(x => x.ClientConnectionId == seeded.ConnectionId, Ct);
                    connection.InactivityExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
                    connection.Revision++;
                    ChangeFeed.Record(db, ChangeKind.ClientConnection, fixture.Tenant, seeded.ConnectionId, connection.Revision);
                    break;
                case "policy" or "tenant-keys" or "client-policy":
                    db.ClientPolicies.Add(change switch
                    {
                        "policy" => new() { TenantId = fixture.Tenant, RequiredAuthenticationContextClass = "stronger" },
                        "client-policy" => new() { TenantId = fixture.Tenant, ApiAccess = ChannelAccessMode.Off },
                        _ => new() { TenantId = fixture.Tenant, PersonalApiKeys = ApiKeyPolicySetting.Disabled }
                    });
                    ChangeFeed.Record(db, ChangeKind.TenantAccess, fixture.Tenant, (string?)null, 1);
                    break;
                case "member-keys":
                    (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.Actor, Ct))
                        .PersonalApiKeys = MemberApiKeyPolicy.Denied;
                    ChangeFeed.Record(db, ChangeKind.MemberAccess, fixture.Tenant, fixture.Actor, 2);
                    break;
                case "group" or "group-keys":
                    db.GroupMembers.Remove(await db.GroupMembers.IgnoreQueryFilters().SingleAsync(x => x.GroupId == group && x.ActorId == fixture.Actor, Ct));
                    ChangeFeed.Record(db, ChangeKind.MemberAccess, fixture.Tenant, fixture.Actor, 2);
                    break;
                case "upstream":
                    (await db.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == fixture.Connection, Ct)).State = SignInConnectionState.Disabled;
                    ChangeFeed.Record(db, ChangeKind.ConnectionConfiguration, fixture.Tenant, fixture.Connection, 2);
                    break;
                case "login-policy":
                    // The workspace allows only another connection.
                    db.TenantSignInConnections.Remove(await db.TenantSignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == fixture.Connection, Ct));
                    db.TenantSignInConnections.Add(new() { TenantId = fixture.Tenant, ConnectionId = fixture.OtherConnection });
                    ChangeFeed.Record(db, ChangeKind.TenantAccess, fixture.Tenant, (string?)null, 2);
                    break;
            }
            await db.SaveChangesAsync(Ct);
        }
        await harness.WaitForFeedAsync();
        var after = (await harness.Store.GetAsync(seeded.AuthorizationId, Ct))!;
        if (change == "upstream")
        {
            // A sign-in connection change drops every held connection; the next request loads it again.
            Assert.NotEmpty(harness.Commands.Commands);
        }
        else
        {
            // The feed reloads the held connection in the background; the request waits for that reload and reads nothing itself.
            Assert.Empty(harness.Commands.Commands);
            Assert.Equal(1, harness.Commands.BackgroundTransactionCommits);
        }
        var database = await DatabaseFormAsync(fixture, seeded.AuthorizationId);
        Assert.Equal(denial, database.Denial);
        if (change == "revocation") Assert.False(after.Inputs.ProtocolValid);
        var stored = StoreForm(after);
        Assert.Equal((database.Denial, database.ExpiresAt, database.Revision, database.ActorKind), (stored.Denial, stored.ExpiresAt, stored.Revision, stored.ActorKind));
        Assert.Equal(database.Capabilities, stored.Capabilities);
    }

    [Theory]
    [InlineData("actor", ClientConnectionDenial.ActorUnavailable)]
    [InlineData("membership", ClientConnectionDenial.MembershipUnavailable)]
    [InlineData("tenant", ClientConnectionDenial.TenantUnavailable)]
    public async Task Product_access_is_left_to_the_gateway(string change, ClientConnectionDenial denial)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var seeded = await InteractiveAsync(fixture);
        await using var harness = await Harness.StartAsync(fixture);
        Assert.True(StoreForm((await harness.Store.GetAsync(seeded.AuthorizationId, Ct))!).IsCurrent);
        await using (var db = fixture.SystemDb())
        {
            switch (change)
            {
                case "actor":
                    (await db.Actors.SingleAsync(x => x.ActorId == fixture.Actor, Ct)).State = ActorState.Disabled;
                    ChangeFeed.Record(db, ChangeKind.ActorSecurity, null, fixture.Actor, 2);
                    break;
                case "membership":
                    (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.Actor, Ct)).State = MembershipState.Suspended;
                    ChangeFeed.Record(db, ChangeKind.MemberAccess, fixture.Tenant, fixture.Actor, 2);
                    break;
                case "tenant":
                    (await db.Tenants.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant, Ct)).State = TenantState.Suspended;
                    ChangeFeed.Record(db, ChangeKind.TenantAccess, fixture.Tenant, (string?)null, 2);
                    break;
            }
            await db.SaveChangesAsync(Ct);
        }
        await harness.WaitForFeedAsync();
        Assert.Equal(denial, (await DatabaseFormAsync(fixture, seeded.AuthorizationId)).Denial);
        Assert.True(StoreForm((await harness.Store.GetAsync(seeded.AuthorizationId, Ct))!).IsCurrent);
    }

    [Fact]
    public async Task Concurrent_first_lookups_share_one_load_and_unknown_connections_are_not_kept()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var seeded = await InteractiveAsync(fixture);
        await using var harness = await Harness.StartAsync(fixture);
        harness.Commands.Reset();
        var loaded = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => harness.Store.GetAsync(seeded.AuthorizationId, Ct).AsTask()));
        Assert.All(loaded, x => Assert.Same(loaded[0], x));
        Assert.Equal(1, harness.Commands.TransactionStarts);
        Assert.Equal(seeded.ConnectionId, loaded[0]!.Inputs.Connection.ClientConnectionId);
        harness.Commands.Reset();
        Assert.Same(loaded[0], await harness.Store.GetAsync(seeded.AuthorizationId, Ct));
        Assert.Empty(harness.Commands.Commands);
        var unknown = Guid.NewGuid();
        Assert.Null(await harness.Store.GetAsync(unknown, Ct));
        harness.Commands.Reset();
        Assert.Null(await harness.Store.GetAsync(unknown, Ct));
        Assert.NotEmpty(harness.Commands.Commands);
    }

    [Fact]
    public async Task A_change_committed_during_a_load_is_not_kept_for_later_requests()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var seeded = await InteractiveAsync(fixture);
        var paused = new PausedLoad();
        await using var harness = await Harness.StartAsync(fixture, interceptor: paused);
        var pending = harness.Store.GetAsync(seeded.AuthorizationId, Ct).AsTask();
        await paused.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await using (var db = fixture.SystemDb())
        {
            (await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().SingleAsync(x => x.Id == seeded.AuthorizationId, Ct)).Status = "revoked";
            ChangeFeed.Record(db, ChangeKind.ClientConnection, fixture.Tenant, seeded.ConnectionId, 2);
            await db.SaveChangesAsync(Ct);
        }
        await harness.WaitForFeedAsync();
        paused.Release.SetResult();
        // The request that arrived before the change keeps the state its load read.
        Assert.True((await pending)!.Inputs.ProtocolValid);
        Assert.False((await harness.Store.GetAsync(seeded.AuthorizationId, Ct))!.Inputs.ProtocolValid);
    }

    [Fact]
    public async Task A_tenant_change_reloads_every_held_connection_in_the_background()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var seeded = new List<ClientConnectionSeed.Seeded>();
        // More connections than concurrent reloads, so later reloads queue.
        for (var i = 0; i < 10; i++) seeded.Add(await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor, kind: ClientConnectionKind.ApiKey));
        await using var harness = await Harness.StartAsync(fixture);
        var held = new List<StoredClientConnection>();
        foreach (var connection in seeded) held.Add((await harness.Store.GetAsync(connection.AuthorizationId, Ct))!);
        harness.Commands.Reset();
        await using (var db = fixture.SystemDb())
        {
            db.ClientPolicies.Add(new() { TenantId = fixture.Tenant, PersonalApiKeys = ApiKeyPolicySetting.Disabled });
            ChangeFeed.Record(db, ChangeKind.TenantAccess, fixture.Tenant, (string?)null, 1);
            await db.SaveChangesAsync(Ct);
        }
        await Eventual.UntilAsync(() => Task.FromResult(harness.Commands.BackgroundTransactionCommits == seeded.Count), "background reloads");
        foreach (var (connection, before) in seeded.Zip(held))
        {
            var after = (await harness.Store.GetAsync(connection.AuthorizationId, Ct))!;
            Assert.NotSame(before, after);
            Assert.Equal(ClientConnectionDenial.ApiKeysDisabled, StoreForm(after).Denial);
        }
        Assert.Empty(harness.Commands.Commands);
        Assert.Equal(seeded.Count, harness.Commands.BackgroundTransactionCommits);
    }

    // A member's API-key policy reloads only that member's connections, group rows reload none, and a tenant policy reloads
    // every connection of the tenant.
    [Fact]
    public async Task Member_changes_reload_only_that_members_connections()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using (var db = fixture.SystemDb())
        {
            db.Memberships.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.OtherActor });
            await db.SaveChangesAsync(Ct);
        }
        var seeded = new List<ClientConnectionSeed.Seeded>();
        foreach (var actor in new[] { fixture.Actor, fixture.Actor, fixture.OtherActor, fixture.OtherActor })
            seeded.Add(await ClientConnectionSeed.ConnectionAsync(fixture, actor, kind: ClientConnectionKind.ApiKey));
        await using var harness = await Harness.StartAsync(fixture);
        var held = new List<StoredClientConnection>();
        foreach (var connection in seeded) held.Add((await harness.Store.GetAsync(connection.AuthorizationId, Ct))!);
        harness.Commands.Reset();
        async Task<StoredClientConnection[]> CurrentAsync() =>
            [.. (await Task.WhenAll(seeded.Select(x => harness.Store.GetAsync(x.AuthorizationId, Ct).AsTask()))).Select(x => x!)];
        async Task CommitAsync(Action<CorfedoDbContext> change)
        {
            await using var db = fixture.SystemDb();
            change(db);
            await db.SaveChangesAsync(Ct);
        }
        await CommitAsync(db => ChangeFeed.Record(db, ChangeKind.GroupAccess, fixture.Tenant, Guid.NewGuid(), 2));
        await harness.WaitForFeedAsync();
        Assert.Equal(held, await CurrentAsync());
        Assert.Equal(0, harness.Commands.BackgroundTransactionCommits);
        await CommitAsync(db =>
        {
            db.Memberships.IgnoreQueryFilters().Single(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor).PersonalApiKeys = MemberApiKeyPolicy.Denied;
            ChangeFeed.Record(db, ChangeKind.MemberAccess, fixture.Tenant, fixture.OtherActor, 3);
        });
        await Eventual.UntilAsync(() => Task.FromResult(harness.Commands.BackgroundTransactionCommits == 2), "member reloads");
        var member = await CurrentAsync();
        Assert.Equal(held[..2], member[..2]);
        Assert.All(member[2..], x => Assert.Equal(ClientConnectionDenial.ApiKeysDisabled, StoreForm(x).Denial));
        await CommitAsync(db =>
        {
            db.ClientPolicies.Add(new() { TenantId = fixture.Tenant, PersonalApiKeys = ApiKeyPolicySetting.Disabled });
            ChangeFeed.Record(db, ChangeKind.TenantAccess, fixture.Tenant, (string?)null, 3);
        });
        await Eventual.UntilAsync(() => Task.FromResult(harness.Commands.BackgroundTransactionCommits == 2 + seeded.Count), "tenant reloads");
        Assert.All(await CurrentAsync(), x => Assert.Equal(ClientConnectionDenial.ApiKeysDisabled, StoreForm(x).Denial));
        await Task.Delay(100, Ct);
        Assert.Empty(harness.Commands.Commands);
        Assert.Equal(2 + seeded.Count, harness.Commands.BackgroundTransactionCommits);
    }

    [Fact]
    public async Task The_least_recently_used_connection_is_evicted_at_the_entry_limit()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var first = await InteractiveAsync(fixture);
        var second = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor, kind: ClientConnectionKind.ApiKey);
        // Room for one connection.
        await using var harness = await Harness.StartAsync(fixture, new SnapshotStoreOptions { MaximumBytes = 4096 });
        var kept = await harness.Store.GetAsync(first.AuthorizationId, Ct);
        await harness.Store.GetAsync(second.AuthorizationId, Ct);
        harness.Commands.Reset();
        await harness.Store.GetAsync(second.AuthorizationId, Ct);
        Assert.Empty(harness.Commands.Commands);
        var reloaded = await harness.Store.GetAsync(first.AuthorizationId, Ct);
        Assert.NotEmpty(harness.Commands.Commands);
        Assert.NotSame(kept, reloaded);
    }

    [Fact]
    public async Task A_stale_feed_fails_closed_and_lookups_recover_with_it()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var seeded = await InteractiveAsync(fixture);
        PostgresTcpFault? fault = null;
        await using var harness = await Harness.StartAsync(fixture, feed: new() { PollInterval = TimeSpan.FromMilliseconds(100), Staleness = TimeSpan.FromSeconds(1) },
            listenerConnection: connection => (fault = new PostgresTcpFault(connection)).ConnectionString);
        await using var _ = fault!;
        var stored = await harness.Store.GetAsync(seeded.AuthorizationId, Ct);
        fault!.Cut();
        await Eventual.UntilAsync(() => Task.FromResult(!harness.Clock.IsFresh), "stale feed");
        Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => harness.Store.GetAsync(seeded.AuthorizationId, Ct).AsTask())).Code);
        fault.Restore();
        await Eventual.UntilAsync(() => Task.FromResult(harness.Clock.IsFresh), "recovered feed");
        Assert.NotNull(await harness.Store.GetAsync(seeded.AuthorizationId, Ct));
        Assert.NotNull(stored);
    }
}
