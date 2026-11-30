using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Data.Tests.Fixtures;
using Corfedo.Runtime.Audit;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Corfedo.Data.Tests.Context;

[Trait("Category", "Integration")]
public sealed class OAuthTransactionTests : IAsyncLifetime
{
    private PostgresDatabase _database = null!;
    private readonly Guid _a = Guid.NewGuid(), _b = Guid.NewGuid(), _actor = Guid.NewGuid();
    private DatabaseAccessScope Tenant(Guid tenant) => new() { Kind = DatabaseAccessKind.Tenant, TenantId = tenant, ActorId = _actor };
    private readonly DatabaseAccessScope _identity = new() { Kind = DatabaseAccessKind.Identity };

    public async ValueTask InitializeAsync()
    {
        _database = await PostgresDatabase.CreateAsync();
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create(_database.ConnectionString), new() { Kind = DatabaseAccessKind.Migration });
        db.AddRange(new Tenant { TenantId = _a, Name = "A", Slug = "tenant-a" }, new Tenant { TenantId = _b, Name = "B", Slug = "tenant-b" }, new Actor { ActorId = _actor },
            new TenantMembership { TenantId = _a, ActorId = _actor }, new TenantMembership { TenantId = _b, ActorId = _actor });
        await db.SaveChangesAsync();
    }
    public ValueTask DisposeAsync() => _database.DisposeAsync();

    /// <summary>Authorization, binding, audit and change feed through the framework manager, in one transaction.</summary>
    private async Task<(Guid Connection, Guid Authorization)> DecideAsync(IServiceProvider services, string applicationId, Guid tenant, bool commit, long? repository = null)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CorfedoDbContext>();
        var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
        var connection = Guid.NewGuid();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var authorization = Guid.Parse((await authorizations.GetIdAsync(await authorizations.CreateAsync(new OpenIddictAuthorizationDescriptor
        {
            ApplicationId = applicationId, Subject = _actor.ToString(), Status = Statuses.Valid, Type = AuthorizationTypes.Permanent,
            CreationDate = DateTimeOffset.UtcNow, Scopes = { "corfedo:repositories:code:read" }
        })))!);
        db.ClientConnections.Add(new()
        {
            ClientConnectionId = connection, AuthorizationId = authorization, TenantId = tenant, ActorId = _actor, ClientId = "native",
            RepositorySelection = repository is null ? RepositorySelectionMode.All : RepositorySelectionMode.Only,
            Resource = "https://api.example", Kind = ClientConnectionKind.Interactive, CapabilityCeiling = ["corfedo:repositories:code:read"],
            CreatedAt = DateTimeOffset.UtcNow, AbsoluteExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        });
        if (repository is { } id)
            db.ClientConnectionRepositories.Add(new() { TenantId = tenant, ClientConnectionId = connection, RepositoryId = id });
        var now = DateTimeOffset.UtcNow;
        new AuditLog(TimeProvider.System).Append(db, AuditSource.OAuth(_actor, tenant, null), AuditActions.ConnectionAuthorized.For(AuditRef.ClientConnection(connection), new()
        {
            Resource = "https://api.example", Scopes = ["corfedo:repositories:code:read"],
            Repositories = repository is null ? ConnectionRepositories.All : ConnectionRepositories.Selected, SelectedRepositories = repository is null ? null : 1,
            ExpiresAt = now.AddDays(30), AuthenticationExpiresAt = now.AddDays(30), InactivityExpiresAt = now.AddDays(30), ExistingConsent = false
        }));
        db.ChangeFeed.Add(new ChangeFeedEntry { Kind = ChangeKind.ClientConnection, TenantId = tenant, Key = connection.ToString(), Revision = 1 });
        await db.SaveChangesAsync();
        if (commit) await transaction.CommitAsync(); else await transaction.RollbackAsync();
        return (connection, authorization);
    }

    private CorfedoDbContext Open(DatabaseAccessScope scope) => new(ProductDatabaseOptions.Create(_database.ConnectionString), scope);

    [Fact]
    public async Task Decision_commits_or_rolls_back_authorization_binding_audit_and_feed_together()
    {
        await using var identity = OAuthStores.Create(_database.ConnectionString, _identity);
        var application = await OAuthStores.RegisterNativeClientAsync(identity);

        var rolledBack = await DecideAsync(identity, application, _a, commit: false);
        await using (var system = Open(new() { Kind = DatabaseAccessKind.System }))
        {
            Assert.Empty(await system.ClientConnections.IgnoreQueryFilters().ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Empty(await system.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.False(await system.AuditEvents.IgnoreQueryFilters().AnyAsync(x => x.SubjectKey == rolledBack.Connection.ToString(), cancellationToken: TestContext.Current.CancellationToken));
            Assert.False(await system.ChangeFeed.IgnoreQueryFilters().AnyAsync(x => x.Key == rolledBack.Connection.ToString(), cancellationToken: TestContext.Current.CancellationToken));
        }

        var committed = await DecideAsync(identity, application, _a, commit: true);
        await using var observer = Open(new() { Kind = DatabaseAccessKind.System });
        Assert.Single(await observer.ClientConnections.IgnoreQueryFilters().Where(x => x.ClientConnectionId == committed.Connection).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await observer.AuditEvents.IgnoreQueryFilters().Where(x => x.SubjectKey == committed.Connection.ToString()).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await observer.ChangeFeed.IgnoreQueryFilters().Where(x => x.Key == committed.Connection.ToString() && x.Kind == ChangeKind.ClientConnection).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Tenant_scopes_read_only_their_own_connections_and_framework_rows_and_write_only_their_tenant()
    {
        await using var tenantA = OAuthStores.Create(_database.ConnectionString, Tenant(_a));
        await using var identity = OAuthStores.Create(_database.ConnectionString, _identity);
        var application = await OAuthStores.RegisterNativeClientAsync(identity);
        var first = await DecideAsync(identity, application, _a, commit: true);
        var second = await DecideAsync(identity, application, _b, commit: true);

        await using (var scope = tenantA.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CorfedoDbContext>();
            Assert.Equal(first.Connection, (await db.ClientConnections.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ClientConnectionId);
            // The framework authorization of this tenant's connection is visible to its managers; another tenant's is not.
            var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
            Assert.NotNull(await authorizations.FindByIdAsync(first.Authorization.ToString("D"), TestContext.Current.CancellationToken));
            Assert.Null(await authorizations.FindByIdAsync(second.Authorization.ToString("D"), TestContext.Current.CancellationToken));
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>().ListAsync(cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
            db.ClientConnections.Add(new() { ClientConnectionId = Guid.NewGuid(), AuthorizationId = first.Authorization, TenantId = _b, ActorId = _actor,
                ClientId = "native", Resource = "r", Kind = ClientConnectionKind.Interactive, CreatedAt = DateTimeOffset.UtcNow, AbsoluteExpiresAt = DateTimeOffset.UtcNow.AddDays(1) });
            Assert.Contains("cannot write this tenant", (await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken))).Message);
        }
        await using (var scope = identity.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CorfedoDbContext>();
            Assert.Empty(await db.ClientConnections.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(2, await db.ClientConnectionsInScope().CountAsync(cancellationToken: TestContext.Current.CancellationToken));
            // The identity scope creates a connection only with an explicit tenant.
            db.ClientConnections.Add(new() { ClientConnectionId = Guid.NewGuid(), AuthorizationId = first.Authorization, TenantId = Guid.Empty, ActorId = _actor,
                ClientId = "native", Resource = "r", Kind = ClientConnectionKind.Interactive, CreatedAt = DateTimeOffset.UtcNow, AbsoluteExpiresAt = DateTimeOffset.UtcNow.AddDays(1) });
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        }
        // The client policy is plain tenant data: the identity scope cannot write it.
        await using (var scope = identity.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CorfedoDbContext>();
            db.ClientPolicies.Add(new() { TenantId = _a, ApiAccess = ChannelAccessMode.Off });
            Assert.Contains("cannot write this tenant", (await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken))).Message);
        }
    }

    [Fact]
    public async Task Binding_identity_and_authorization_are_immutable_and_revision_is_a_concurrency_token()
    {
        await using var identity = OAuthStores.Create(_database.ConnectionString, _identity);
        var application = await OAuthStores.RegisterNativeClientAsync(identity);
        var decision = await DecideAsync(identity, application, _a, commit: true);

        foreach (var mutate in new Action<ClientConnection>[] { x => x.AuthorizationId = Guid.NewGuid(), x => x.ActorId = Guid.NewGuid(),
            x => x.RepositorySelection = RepositorySelectionMode.Only, x => x.ClientId = "other", x => x.Resource = "other", x => x.CapabilityCeiling = ["corfedo:repositories:code:read", "more"], x => x.AbsoluteExpiresAt = DateTimeOffset.UtcNow.AddYears(1) })
        {
            await using var scope = identity.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CorfedoDbContext>();
            mutate(await db.ClientConnectionsInScope().SingleAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Contains("immutable", (await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken))).Message);
        }

        await using var first = identity.CreateAsyncScope();
        await using var second = identity.CreateAsyncScope();
        var one = await first.ServiceProvider.GetRequiredService<CorfedoDbContext>().ClientConnectionsInScope().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        var two = await second.ServiceProvider.GetRequiredService<CorfedoDbContext>().ClientConnectionsInScope().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        one.LastUsedAt = DateTimeOffset.UtcNow; one.Revision++;
        await first.ServiceProvider.GetRequiredService<CorfedoDbContext>().SaveChangesAsync(TestContext.Current.CancellationToken);
        two.LastUsedAt = DateTimeOffset.UtcNow; two.Revision++;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.ServiceProvider.GetRequiredService<CorfedoDbContext>().SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(decision.Connection, one.ClientConnectionId);
    }

    [Fact]
    public async Task Selection_rows_reject_foreign_tenants_and_follow_connection_rollback_and_deletion()
    {
        var a = Corfedo.Testing.Catalog.CatalogTestData.NewRepository(_a);
        var b = Corfedo.Testing.Catalog.CatalogTestData.NewRepository(_b);
        await using (var db = Open(new() { Kind = DatabaseAccessKind.System }))
        { db.AddRange(a, b); await db.SaveChangesAsync(TestContext.Current.CancellationToken); }
        await using var identity = OAuthStores.Create(_database.ConnectionString, _identity);
        var application = await OAuthStores.RegisterNativeClientAsync(identity);
        await DecideAsync(identity, application, _a, commit: false, repository: a.RepositoryId);
        await using (var db = Open(_identity))
            Assert.Empty(await db.ClientConnectionRepositories.IgnoreQueryFilters().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        var connection = await DecideAsync(identity, application, _a, commit: true, repository: a.RepositoryId);
        await using (var db = Open(Tenant(_b)))
            Assert.Empty(await db.ClientConnectionRepositories.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        foreach (var row in new[]
        {
            new ClientConnectionRepository { TenantId = _b, ClientConnectionId = connection.Connection, RepositoryId = b.RepositoryId },
            new ClientConnectionRepository { TenantId = _a, ClientConnectionId = connection.Connection, RepositoryId = b.RepositoryId }
        })
        {
            await using var db = Open(_identity);
            db.ClientConnectionRepositories.Add(row);
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
            Assert.Equal(Npgsql.PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<Npgsql.PostgresException>(error.InnerException).SqlState);
        }
        await using (var db = Open(new() { Kind = DatabaseAccessKind.System }))
        {
            db.Remove(await db.Repositories.IgnoreQueryFilters().SingleAsync(x => x.RepositoryId == a.RepositoryId, cancellationToken: TestContext.Current.CancellationToken));
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
            var restriction = Assert.IsType<Npgsql.PostgresException>(error.InnerException);
            Assert.Equal(Npgsql.PostgresErrorCodes.RestrictViolation, restriction.SqlState);
            Assert.Contains("client_connection_repositories", restriction.Message);
        }
        await using (var db = Open(_identity))
        {
            db.Remove(await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().SingleAsync(x => x.Id == connection.Authorization, cancellationToken: TestContext.Current.CancellationToken));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            Assert.Empty(await db.ClientConnectionRepositories.IgnoreQueryFilters().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task Framework_redemption_and_revocation_pass_product_write_validation_and_reject_failures()
    {
        await using var identity = OAuthStores.Create(_database.ConnectionString, _identity);
        var application = await OAuthStores.RegisterNativeClientAsync(identity);
        var decision = await DecideAsync(identity, application, _a, commit: true);

        await using var scope = identity.CreateAsyncScope();
        var tokens = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
        var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
        var token = await tokens.CreateAsync(new OpenIddictTokenDescriptor
        {
            AuthorizationId = decision.Authorization.ToString(), ApplicationId = application, Subject = _actor.ToString(), Status = Statuses.Valid,
            Type = TokenTypeIdentifiers.RefreshToken, CreationDate = DateTimeOffset.UtcNow, ExpirationDate = DateTimeOffset.UtcNow.AddHours(1)
        }, TestContext.Current.CancellationToken);
        Assert.True(await tokens.TryRedeemAsync(token, TestContext.Current.CancellationToken));
        Assert.Equal(Statuses.Redeemed, await tokens.GetStatusAsync(token, TestContext.Current.CancellationToken));
        var authorization = (await authorizations.FindByIdAsync(decision.Authorization.ToString(), TestContext.Current.CancellationToken))!;
        Assert.True(await authorizations.TryRevokeAsync(authorization, TestContext.Current.CancellationToken));
        Assert.Equal(1, await tokens.RevokeByAuthorizationIdAsync(decision.Authorization.ToString(), TestContext.Current.CancellationToken));

        // Another tenant's scope cannot observe the framework rows, so it cannot revoke them.
        await using var tenantB = OAuthStores.Create(_database.ConnectionString, Tenant(_b));
        await using var tenantScope = tenantB.CreateAsyncScope();
        Assert.Null(await tenantScope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>().FindByIdAsync(decision.Authorization.ToString(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Pruning_removes_only_the_pruned_authorizations_binding_and_keeps_audit_and_other_connections()
    {
        await using var identity = OAuthStores.Create(_database.ConnectionString, _identity);
        var application = await OAuthStores.RegisterNativeClientAsync(identity);
        var revoked = await DecideAsync(identity, application, _a, commit: true);
        var live = await DecideAsync(identity, application, _a, commit: true);
        await using (var scope = identity.CreateAsyncScope())
        {
            var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
            Assert.True(await authorizations.TryRevokeAsync((await authorizations.FindByIdAsync(revoked.Authorization.ToString(), TestContext.Current.CancellationToken))!, TestContext.Current.CancellationToken));
        }
        await using (var scope = identity.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CorfedoDbContext>();
            await using (var outer = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken))
            {
                var threshold = DateTimeOffset.UtcNow.AddSeconds(1);
                Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>().PruneAsync(threshold, TestContext.Current.CancellationToken));
                await outer.RollbackAsync(TestContext.Current.CancellationToken);
            }
        }
        await using (var scope = identity.CreateAsyncScope())
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>().PruneAsync(DateTimeOffset.UtcNow.AddSeconds(1), TestContext.Current.CancellationToken));
        await using var observer = Open(new() { Kind = DatabaseAccessKind.System });
        var remaining = await observer.ClientConnections.IgnoreQueryFilters().Select(x => x.ClientConnectionId).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal([live.Connection], remaining);
        Assert.True(await observer.AuditEvents.IgnoreQueryFilters().AnyAsync(x => x.SubjectKey == revoked.Connection.ToString(), cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Suspended_membership_does_not_block_connection_revocation_and_removed_membership_is_restricted()
    {
        await using var identity = OAuthStores.Create(_database.ConnectionString, _identity);
        var application = await OAuthStores.RegisterNativeClientAsync(identity);
        var decision = await DecideAsync(identity, application, _a, commit: true);
        await using (var system = Open(new() { Kind = DatabaseAccessKind.System }))
        {
            var membership = await system.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == _a, cancellationToken: TestContext.Current.CancellationToken);
            membership.State = MembershipState.Suspended;
            await system.SaveChangesAsync(TestContext.Current.CancellationToken);
            system.Remove(membership);
            await Assert.ThrowsAsync<DbUpdateException>(() => system.SaveChangesAsync(TestContext.Current.CancellationToken));
        }
        await using var scope = identity.CreateAsyncScope();
        var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
        Assert.True(await authorizations.TryRevokeAsync((await authorizations.FindByIdAsync(decision.Authorization.ToString(), TestContext.Current.CancellationToken))!, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Database_roles_separate_validation_reads_from_issuer_writes()
    {
        await using var identity = OAuthStores.Create(_database.ConnectionString, _identity);
        var application = await OAuthStores.RegisterNativeClientAsync(identity);
        var decision = await DecideAsync(identity, application, _a, commit: true);

        var validation = await _database.CreateOAuthValidationConnectionAsync();
        await using (var db = new Npgsql.NpgsqlConnection(validation))
        {
            await db.OpenAsync(TestContext.Current.CancellationToken);
            Assert.Equal(1L, await Scalar(db, "SELECT count(*) FROM oauth.client_connections"));
            Assert.Equal(1L, await Scalar(db, "SELECT count(*) FROM oauth.authorizations"));
            Assert.Equal(1L, await Scalar(db, "SELECT count(*) FROM oauth.applications"));
            Assert.Equal(1L, await Scalar(db, "SELECT count(*) FROM identity.memberships WHERE \"TenantId\" = '" + _a + "'"));
            foreach (var forbidden in new[] { "UPDATE oauth.authorizations SET \"Status\" = 'revoked'", "DELETE FROM oauth.tokens", "INSERT INTO oauth.client_assertion_uses VALUES ('c','j',now())",
                "UPDATE oauth.applications SET \"Permissions\" = '[]'", "SELECT count(*) FROM oauth.scopes", "SELECT count(*) FROM system.browser_tickets", "SELECT count(*) FROM system.data_protection_keys", "CREATE TABLE oauth.x (a int)" })
                await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Scalar(db, forbidden));
        }
        var issuer = await _database.CreateOAuthIssuerConnectionAsync();
        await using (var db = new Npgsql.NpgsqlConnection(issuer))
        {
            await db.OpenAsync(TestContext.Current.CancellationToken);
            Assert.Equal(1L, await Scalar(db, "UPDATE oauth.authorizations SET \"Status\" = 'revoked' RETURNING 1"));
            Assert.Equal(0L, await Scalar(db, "SELECT count(*) FROM oauth.tokens"));
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Scalar(db, "CREATE TABLE oauth.x (a int)"));
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Scalar(db, "UPDATE identity.memberships SET \"State\" = 1"));
        }
        Assert.Equal(decision.Authorization, Guid.Parse(decision.Authorization.ToString()));
    }

    private static async Task<long> Scalar(Npgsql.NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand(); command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
