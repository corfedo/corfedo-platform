using Corfedo.Testing.Identity;
using Corfedo.Testing.Changes;
using Corfedo.Testing.Processes;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Corfedo.Contracts.Identity;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Transactions;
using Corfedo.Data.Context;
using Corfedo.Host.Roles;
using Corfedo.Host.Transport;
using Corfedo.Identity.Composition;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Identity.Sessions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Corfedo.Identity.Tests.Sessions;

[Trait("Category", "Integration")]
public sealed class BrowserStorageTests
{
    [Fact]
    public async Task Independent_replicas_share_encrypted_keys_and_retain_old_key_material_after_rotation()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var connection = await fixture.Database.CreateAuthenticationConnectionAsync();
        var oldKey = RandomNumberGenerator.GetBytes(32);
        using var first = await Replica(fixture, connection, new("old", new Dictionary<string, byte[]> { ["old"] = oldKey }));
        var protectedText = first.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("shared-session");
        using var second = await Replica(fixture, connection, new("new", new Dictionary<string, byte[]> { ["old"] = oldKey, ["new"] = RandomNumberGenerator.GetBytes(32) }));
        Assert.Equal("shared-session", second.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(protectedText));
        second.GetRequiredService<IKeyManager>().CreateNewKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(90));
        await using var db = fixture.SystemDb();
        var rows = await db.DataProtectionKeys.ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => { Assert.Contains("corfedo-key", row.Xml); Assert.DoesNotContain("<masterKey", row.Xml); });
        Assert.Contains(rows, row => row.Xml.Contains("new", StringComparison.Ordinal));
        using var wrong = await Replica(fixture, connection, new("old", new Dictionary<string, byte[]> { ["old"] = RandomNumberGenerator.GetBytes(32) }));
        Assert.ThrowsAny<CryptographicException>(() => wrong.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(protectedText));
    }

    [Fact]
    public async Task Ticket_is_encrypted_shared_and_late_renewal_cannot_restore_removed_ticket()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var connection = await fixture.Database.CreateAuthenticationConnectionAsync();
        var key = RandomNumberGenerator.GetBytes(32);
        using var first = await Replica(fixture, connection, Encryption(key));
        using var second = await Replica(fixture, connection, Encryption(key));
        var a = Tickets(first); var b = Tickets(second);
        var ticket = Ticket(fixture);
        var handle = await a.StoreAsync(ticket, TestContext.Current.CancellationToken);
        var read = await b.RetrieveAsync(handle, TestContext.Current.CancellationToken);
        Assert.NotNull(read);
        Assert.Equal(fixture.Actor, AuthenticationIdentity.Identifier(read.Principal, AuthenticationIdentity.ActorClaim));
        await using (var db = fixture.SystemDb())
        {
            var row = await db.BrowserTickets.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.NotEqual(handle, row.TicketHash);
            Assert.NotEqual(TicketSerializer.Default.Serialize(ticket), row.ProtectedTicket);
        }
        await Task.WhenAll(a.RenewAsync(handle, ticket, TestContext.Current.CancellationToken), b.RemoveAsync(handle, TestContext.Current.CancellationToken));
        await a.RenewAsync(handle, ticket, TestContext.Current.CancellationToken);
        // Removal announces the session, so both replicas drop the ticket they hold.
        await Eventual.UntilAsync(async () => await a.RetrieveAsync(handle, TestContext.Current.CancellationToken) is null
            && await b.RetrieveAsync(handle, TestContext.Current.CancellationToken) is null, "removed ticket on both replicas");
    }

    // Each change records the announcement its writer records; a warm replica admits the ticket until the row reaches it, and the
    // transactional renewal rejects it at once.
    [Theory]
    [InlineData("revoked")]
    [InlineData("expired")]
    [InlineData("actor-disabled")]
    [InlineData("actor-revision")]
    [InlineData("connection-disabled")]
    public async Task Warm_replica_fails_admission_after_an_announced_change(string change)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var connection = await fixture.Database.CreateAuthenticationConnectionAsync();
        using var replica = await Replica(fixture, connection, Encryption(RandomNumberGenerator.GetBytes(32)));
        var store = Tickets(replica);
        var handle = await store.StoreAsync(Ticket(fixture), TestContext.Current.CancellationToken);
        Assert.NotNull(await store.RetrieveAsync(handle, TestContext.Current.CancellationToken));
        await using (var db = fixture.SystemDb())
        {
            var session = await db.AuthenticationSessions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            var actor = await db.Actors.SingleAsync(x => x.ActorId == fixture.Actor, cancellationToken: TestContext.Current.CancellationToken);
            var provider = await db.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == fixture.Connection, cancellationToken: TestContext.Current.CancellationToken);
            switch (change)
            {
                case "revoked": session.RevokedAt = DateTimeOffset.UtcNow; break;
                case "expired": session.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1); break;
                case "actor-disabled": actor.State = Corfedo.Data.Entities.Identity.ActorState.Disabled; break;
                case "actor-revision": actor.SecurityRevision++; break;
                case "connection-disabled": provider.State = Corfedo.Data.Entities.Identity.SignInConnectionState.Disabled; break;
            }
            if (change is "revoked" or "expired") session.Revision++;
            if (change == "connection-disabled") provider.Revision++;
            ChangeFeed.Record(db, change switch { "revoked" or "expired" => ChangeKind.SessionSecurity, "connection-disabled" => ChangeKind.ConnectionConfiguration,
                _ => ChangeKind.ActorSecurity }, null, change switch { "revoked" or "expired" => session.SessionId, "connection-disabled" => provider.ConnectionId,
                _ => actor.ActorId }, change switch { "revoked" or "expired" => session.Revision, "connection-disabled" => provider.Revision, _ => actor.SecurityRevision });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RenewAsync(handle, Ticket(fixture), TestContext.Current.CancellationToken));
        await Eventual.UntilAsync(async () => await store.RetrieveAsync(handle, TestContext.Current.CancellationToken) is null, "announced change on the warm replica");
    }

    [Fact]
    public async Task Malformed_or_foreign_ticket_authority_and_overlong_expiry_are_rejected()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var replica = await Replica(fixture, fixture.Database.ConnectionString, Encryption(RandomNumberGenerator.GetBytes(32)));
        var store = Tickets(replica);
        var ticket = Ticket(fixture);
        ((ClaimsIdentity)ticket.Principal.Identity!).AddClaim(new(AuthenticationIdentity.ActorClaim, fixture.OtherActor.ToString("D")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.StoreAsync(ticket, TestContext.Current.CancellationToken));
        ticket = Ticket(fixture);
        ticket.Properties.ExpiresUtc = DateTimeOffset.UtcNow.AddDays(1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.StoreAsync(ticket, TestContext.Current.CancellationToken));
        Assert.Null(await store.RetrieveAsync("invalid-handle", TestContext.Current.CancellationToken));
        await using var db = fixture.SystemDb();
        Assert.Empty(await db.BrowserTickets.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // Warm retrieval reads no PostgreSQL; a held ticket is not admitted once the replica stops following the change feed.
    [Fact]
    public async Task Stale_change_feed_cannot_reuse_a_previously_read_ticket()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var connection = await fixture.Database.CreateAuthenticationConnectionAsync();
        using var replica = await Replica(fixture, connection, Encryption(RandomNumberGenerator.GetBytes(32)), new() { PollInterval = TimeSpan.FromMilliseconds(50), Staleness = TimeSpan.FromSeconds(1) });
        var store = Tickets(replica);
        var handle = await store.StoreAsync(Ticket(fixture), TestContext.Current.CancellationToken);
        Assert.NotNull(await store.RetrieveAsync(handle, TestContext.Current.CancellationToken));
        await fixture.Database.RevokeSessionReadsAsync(connection);
        Assert.NotNull(await store.RetrieveAsync(handle, TestContext.Current.CancellationToken));
        await replica.GetRequiredService<ChangeFeedListener>().StopAsync(TestContext.Current.CancellationToken);
        await Eventual.UntilAsync(async () => (await Assert.ThrowsAsync<OperationFailure>(() => store.RetrieveAsync(handle, TestContext.Current.CancellationToken))).Code
            == FailureCode.Unavailable, "stale feed");
    }

    [Fact]
    public async Task Stored_ticket_tampering_is_rejected_and_identity_scope_cannot_read_ticket_material()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        using var replica = await Replica(fixture, fixture.Database.ConnectionString, Encryption(RandomNumberGenerator.GetBytes(32)));
        var store = Tickets(replica);
        var handle = await store.StoreAsync(Ticket(fixture), TestContext.Current.CancellationToken);
        await using (var db = fixture.SystemDb())
        {
            var row = await db.BrowserTickets.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            row.ProtectedTicket = RandomNumberGenerator.GetBytes(100);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        Assert.Null(await store.RetrieveAsync(handle, TestContext.Current.CancellationToken));
        await using var identity = new CorfedoDbContext(ProductDatabaseOptions.Create(fixture.Database.ConnectionString), new() { Kind = DatabaseAccessKind.Identity });
        Assert.Empty(await identity.BrowserTickets.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await identity.DataProtectionKeys.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Database_credentials_separate_authentication_material_from_business_mutations()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var runtime = await fixture.Database.CreateRuntimeConnectionAsync();
        await using (var db = new CorfedoDbContext(ProductDatabaseOptions.Create(runtime), new() { Kind = DatabaseAccessKind.System }))
        {
            var denied = await Assert.ThrowsAsync<PostgresException>(() => db.DataProtectionKeys.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            await Assert.ThrowsAsync<PostgresException>(() => db.BrowserTickets.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<PostgresException>(() => db.InstallationSecrets.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        var authentication = await fixture.Database.CreateAuthenticationConnectionAsync();
        await using var auth = new CorfedoDbContext(ProductDatabaseOptions.Create(authentication), new() { Kind = DatabaseAccessKind.System });
        // The authentication role reads connection client secrets and installation secrets.
        Assert.NotEmpty(await auth.SignInSecrets.IgnoreQueryFilters().ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        await auth.InstallationSecrets.ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        auth.Tenants.Add(new() { TenantId = Guid.NewGuid(), Name = "unauthorized", Slug = "unauthorized" });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => auth.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    [Fact]
    public async Task Framework_key_and_ticket_operations_do_not_join_a_callers_ambient_transaction()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var connection = await fixture.Database.CreateAuthenticationConnectionAsync();
        using var replica = await Replica(fixture, connection, Encryption(RandomNumberGenerator.GetBytes(32)));
        string handle;
        string protectedValue;
        using (var caller = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            protectedValue = replica.GetRequiredService<IDataProtectionProvider>().CreateProtector("ambient-test").Protect("session");
            handle = await Tickets(replica).StoreAsync(Ticket(fixture), TestContext.Current.CancellationToken);
        }
        Assert.NotNull(await Tickets(replica).RetrieveAsync(handle, TestContext.Current.CancellationToken));
        Assert.Equal("session", replica.GetRequiredService<IDataProtectionProvider>().CreateProtector("ambient-test").Unprotect(protectedValue));
        await using var db = fixture.SystemDb();
        Assert.Single(await db.BrowserTickets.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await db.DataProtectionKeys.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    private static Keys Encryption(byte[] key) => new("test", new Dictionary<string, byte[]> { ["test"] = key });

    /// <summary>The product secret keys of a replica: the active one and the others it can decrypt with.</summary>
    private sealed record Keys(string Active, Dictionary<string, byte[]> All);

    // One process's browser storage, a slice of browser sign-in following the change feed with its own listener, over product secret keys of its own.
    private static async Task<Replica> Replica(IdentityFixture fixture, string connection, Keys keys, ChangeFeedOptions? feed = null)
    {
        var files = new ProfileFiles();
        Microsoft.AspNetCore.Builder.WebApplication host;
        try
        {
            foreach (var (id, key) in keys.All.Where(key => key.Key != keys.Active)) files.AddSecretKey(id, key);
            files.ActivateSecretKey(keys.Active, keys.All[keys.Active]);
            host = ProfileHost.BuildWebSlice("issuer", root => root.Requires<BrowserSignIn>().Requires<PublicListener>()
                .Requires<OperationCatalogueComponent>(), ProfileHost.Configuration(files, OidcTestWorkspace.Hosting, fixture.Database.ConnectionString, connection,
                    feed is null ? null : ProfileHost.Values(feed)));
        }
        catch { files.Dispose(); throw; }
        var replica = new Replica(host, files);
        try
        {
            await host.StartAsync(TestContext.Current.CancellationToken);
            await FeedClocks.ReadyAsync(host.Services);
        }
        catch { await replica.DisposeAsync(); throw; }
        return replica;
    }
    private static PostgresBrowserTickets Tickets(IServiceProvider replica) =>
        (PostgresBrowserTickets)replica.GetRequiredService<ITicketStore>();
    private static AuthenticationTicket Ticket(IdentityFixture fixture) => new(new ClaimsPrincipal(new ClaimsIdentity([
        new(AuthenticationIdentity.ActorClaim, fixture.Actor.ToString("D")), new(AuthenticationIdentity.SessionClaim, fixture.Session.ToString("D")),
        new(AuthenticationIdentity.ConnectionClaim, fixture.Connection.ToString("D"))], AuthenticationIdentity.BrowserScheme)),
        new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(30) }, AuthenticationIdentity.BrowserScheme);
}

/// <summary>A started browser storage process and the files it reads, stopped and deleted on disposal.</summary>
internal sealed class Replica(Microsoft.AspNetCore.Builder.WebApplication host, ProfileFiles files) : IServiceProvider, IDisposable, IAsyncDisposable
{
    public object? GetService(Type serviceType) => host.Services.GetService(serviceType);

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await host.StopAsync(timeout.Token); }
        finally
        {
            await host.DisposeAsync();
            files.Dispose();
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
