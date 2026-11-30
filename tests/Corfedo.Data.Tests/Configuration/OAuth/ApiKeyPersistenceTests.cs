using Corfedo.Data.Entities.OAuth;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenIddict.EntityFrameworkCore.Models;

namespace Corfedo.Data.Tests.Configuration.OAuth;

[Trait("Category", "Integration")]
public sealed class ApiKeyPersistenceTests
{
    [Theory]
    [InlineData(ClientConnectionKind.ApiKey, null)]
    [InlineData(ClientConnectionKind.ApiKey, "")]
    [InlineData(ClientConnectionKind.Interactive, "label")]
    public async Task Labels_are_required_only_for_api_keys(ClientConnectionKind kind, string? label)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using var db = fixture.SystemDb();
        var connection = Connection(fixture, kind, label);
        db.AddRange(new OpenIddictEntityFrameworkCoreAuthorization<Guid> { Id = connection.AuthorizationId }, connection);
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal("client_connection_label", Assert.IsType<PostgresException>(failure.InnerException).ConstraintName);
    }

    [Fact]
    public async Task One_application_can_have_only_one_api_key_connection()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using var db = fixture.SystemDb();
        foreach (var connection in new[] { Connection(fixture), Connection(fixture) })
        {
            db.AddRange(new OpenIddictEntityFrameworkCoreAuthorization<Guid> { Id = connection.AuthorizationId }, connection);
        }
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal("IX_client_connections_ClientId", Assert.IsType<PostgresException>(failure.InnerException).ConstraintName);
    }

    [Fact]
    public async Task A_committed_interactive_proof_binding_cannot_be_changed_or_cleared()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var connection = Connection(fixture, ClientConnectionKind.Interactive, null);
        await using (var db = fixture.SystemDb())
        {
            db.AddRange(new OpenIddictEntityFrameworkCoreAuthorization<Guid> { Id = connection.AuthorizationId }, connection);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using (var db = fixture.TenantDb())
        {
            (await db.ClientConnections.SingleAsync(TestContext.Current.CancellationToken)).DpopJkt = new string('a', 43);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        foreach (var replacement in new string?[] { null, new string('b', 43) })
        {
            await using var db = fixture.TenantDb();
            (await db.ClientConnections.SingleAsync(TestContext.Current.CancellationToken)).DpopJkt = replacement;
            Assert.Contains("immutable", (await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken))).Message);
        }
    }

    [Fact]
    public async Task Replay_arbitration_uses_both_thumbprint_and_identifier_and_has_a_pruning_index()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        await using (var db = fixture.SystemDb())
        {
            db.DpopProofUses.AddRange(new() { Jkt = "a", Jti = "one", ExpiresAt = now }, new() { Jkt = "b", Jti = "one", ExpiresAt = now },
                new() { Jkt = "a", Jti = "two", ExpiresAt = now });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            Assert.Equal(3, await db.DpopProofUses.CountAsync(TestContext.Current.CancellationToken));
            Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM pg_indexes WHERE schemaname = 'oauth' AND tablename = 'dpop_proof_uses' AND indexdef LIKE '%ExpiresAt%'").SingleAsync(TestContext.Current.CancellationToken));
        }
        await using (var db = fixture.SystemDb())
        {
            db.DpopProofUses.Add(new() { Jkt = "a", Jti = "one", ExpiresAt = now.AddHours(1) });
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(failure.InnerException).SqlState);
        }
        await using var tenant = fixture.TenantDb();
        Assert.Empty(await tenant.DpopProofUses.ToArrayAsync(TestContext.Current.CancellationToken));
        tenant.DpopProofUses.Add(new() { Jkt = "a", Jti = "three", ExpiresAt = now });
        await Assert.ThrowsAsync<InvalidOperationException>(() => tenant.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    private static ClientConnection Connection(IdentityFixture fixture, ClientConnectionKind kind = ClientConnectionKind.ApiKey, string? label = "API key") => new()
    {
        ClientConnectionId = Guid.NewGuid(), AuthorizationId = Guid.NewGuid(), TenantId = fixture.Tenant, ActorId = fixture.Actor,
        ClientId = "ck_test", Resource = "https://api.test/", Kind = kind, Label = label, CreatedByActorId = fixture.Actor,
        CreatedAt = DateTimeOffset.UtcNow, AbsoluteExpiresAt = DateTimeOffset.UtcNow.AddDays(10)
    };
}
