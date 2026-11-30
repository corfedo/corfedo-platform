using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using System.Security.Cryptography;
using Corfedo.Data.Configuration;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Data.Tests.Configuration.Catalog;

[Trait("Category", "Integration")]
public sealed class CatalogPersistenceTests : IAsyncLifetime
{
    private IdentityFixture _identity = null!;
    private long _repository, _foreignRepository;
    private Guid _connection, _foreignConnection, _secret, _foreignSecret, _context, _foreignContext;
    public async ValueTask InitializeAsync()
    {
        _identity = await IdentityFixture.CreateAsync();
        (_repository, _connection, _secret, _context) = await SeedAsync(_identity.Tenant, "main");
        (_foreignRepository, _foreignConnection, _foreignSecret, _foreignContext) = await SeedAsync(_identity.OtherTenant, "foreign");
    }
    public ValueTask DisposeAsync() => _identity.DisposeAsync();
    private async Task<(long, Guid, Guid, Guid)> SeedAsync(Guid tenant, string name)
    {
        await using var db = _identity.TenantDb(tenant);
        using var encryption = new SecretEncryption("catalog-test", new Dictionary<string, byte[]> { ["catalog-test"] = RandomNumberGenerator.GetBytes(32) });
        var secret = new SecretStorage(db, encryption).AddTenant(tenant, "forge-token", "test-token"u8);
        var repository = CatalogTestData.NewRepository(tenant, name);
        var connection = new ForgeConnection { ForgeConnectionId = Guid.NewGuid(), TenantId = tenant,
            ForgeOrigin = "https://github.com", Name = name, CredentialRef = secret, BudgetScope = "test" };
        var context = new SavedRepositoryContext { ContextId = Guid.NewGuid(), TenantId = tenant, ActorId = _identity.Actor, Name = name };
        db.AddRange(repository, connection, context);
        await db.SaveChangesAsync();
        db.AddRange(new RepositoryConnection { TenantId = tenant, RepositoryId = repository.RepositoryId, ForgeConnectionId = connection.ForgeConnectionId },
            new RepositoryIndexConfiguration { TenantId = tenant, RepositoryId = repository.RepositoryId, SettingsHash = SHA256.HashData("configuration"u8),
                Settings = new() { ExcludeOverrides = [".git/**"], IncludeOverrides = ["src/**"], MaxFileBytes = 1024, MaxPartitionBytes = 4096 } },
            new RepositoryActorGrant { TenantId = tenant, RepositoryId = repository.RepositoryId, ActorId = _identity.Actor },
            new SavedContextRepository { TenantId = tenant, ContextId = context.ContextId, RepositoryId = repository.RepositoryId });
        if (tenant == _identity.Tenant) db.RepositoryGroupGrants.Add(new() { TenantId = tenant, RepositoryId = repository.RepositoryId, GroupId = _identity.Group });
        await db.SaveChangesAsync();
        return (repository.RepositoryId, connection.ForgeConnectionId, secret, context.ContextId);
    }
    [Fact]
    public async Task Forge_identity_and_authentication_configuration_support_independent_provider_kinds()
    {
        await using var db = _identity.TenantDb();
        var providers = Enum.GetValues<ForgeProvider>().Where(x => x != ForgeProvider.GitHub).ToArray();
        foreach (var provider in providers)
        {
            db.Repositories.Add(new() { TenantId = _identity.Tenant, Provider = provider, ForgeOrigin = "https://forge.example",
                ExternalRepositoryId = "opaque:project/key", CurrentName = "team/project", CloneUrl = "https://forge.example/team/project.git" });
            db.ForgeConnections.Add(new() { TenantId = _identity.Tenant, ForgeConnectionId = Guid.NewGuid(), Provider = provider,
                ForgeOrigin = "https://forge.example", Name = provider.ToString(), CredentialKind = ForgeCredentialKind.GitLabToken, CredentialRef = _secret, BudgetScope = "test" });
        }
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(providers.Length, await db.ForgeConnections.CountAsync(x => x.CredentialKind == ForgeCredentialKind.GitLabToken, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(providers.Length, await db.Repositories.CountAsync(x => x.ExternalRepositoryId == "opaque:project/key", cancellationToken: TestContext.Current.CancellationToken));
        db.ForgeConnections.Add(new() { TenantId = _identity.Tenant, ForgeConnectionId = Guid.NewGuid(), Provider = ForgeProvider.GitLab,
            ForgeOrigin = "https://forge.example", Name = "Unknown kind", CredentialKind = (ForgeCredentialKind)99, CredentialRef = _secret, BudgetScope = "test" });
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(failure.InnerException).SqlState);
    }

    [Fact]
    public async Task Catalogue_children_are_tenant_filtered_and_share_the_existing_model()
    {
        await using var a = _identity.TenantDb(); await using var b = _identity.TenantDb(_identity.OtherTenant);
        await using var system = _identity.SystemDb();
        Assert.Same(a.Model, b.Model); Assert.Same(a.Model, system.Model);
        Assert.Equal(_repository, (await a.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).RepositoryId);
        Assert.Equal(_foreignRepository, (await b.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).RepositoryId);
        Assert.Empty(await system.Repositories.ToListAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await system.ForgeConnections.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await a.RepositoryConnections.ToListAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Single(await a.RepositoryIndexConfigurations.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await a.RepositoryActorGrants.ToListAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Single(await a.RepositoryGroupGrants.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await a.SavedRepositoryContexts.ToListAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Single(await a.SavedContextRepositories.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await b.RepositoryGroupGrants.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        // Rate-limit state belongs to a forge budget scope, which connections of several tenants can share; the search history preference
        // belongs to the actor in every tenant.
        Assert.All(a.Model.GetEntityTypes().Where(x => x.ClrType.Namespace == typeof(Repository).Namespace
                && x.ClrType != typeof(ForgeThrottle) && x.ClrType != typeof(SearchHistoryPreference)),
            x => Assert.Equal(PersistenceClassification.TenantOwned, x.ClassificationOf()));
        var joined = await (from link in a.RepositoryConnections join repository in a.Repositories
            on new { link.TenantId, link.RepositoryId } equals new { repository.TenantId, repository.RepositoryId }
            join connection in a.ForgeConnections on new { link.TenantId, link.ForgeConnectionId }
                equals new { connection.TenantId, connection.ForgeConnectionId } select repository.RepositoryId).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(new[] { _repository }, joined);
    }

    [Theory]
    [InlineData("repository-link")] [InlineData("connection-link")] [InlineData("credential")]
    [InlineData("configuration")] [InlineData("actor-grant")] [InlineData("group-grant")]
    [InlineData("context-link")] [InlineData("context-repository")]
    public async Task PostgreSQL_rejects_foreign_canonical_relationships(string relationship)
    {
        await using var db = _identity.TenantDb(); var tenant = _identity.Tenant;
        object invalid = relationship switch
        {
            "repository-link" => new RepositoryConnection { TenantId = tenant, RepositoryId = _foreignRepository, ForgeConnectionId = _connection },
            "connection-link" => new RepositoryConnection { TenantId = tenant, RepositoryId = _repository, ForgeConnectionId = _foreignConnection },
            "credential" => new ForgeConnection { TenantId = tenant, ForgeConnectionId = Guid.NewGuid(), ForgeOrigin = "https://github.com", CredentialRef = _foreignSecret, BudgetScope = "test" },
            "configuration" => new RepositoryIndexConfiguration { TenantId = tenant, RepositoryId = _foreignRepository, SettingsHash = new byte[32] },
            "actor-grant" => new RepositoryActorGrant { TenantId = tenant, RepositoryId = _foreignRepository, ActorId = _identity.Actor },
            "group-grant" => new RepositoryGroupGrant { TenantId = tenant, RepositoryId = _foreignRepository, GroupId = _identity.Group },
            "context-link" => new SavedContextRepository { TenantId = tenant, ContextId = _foreignContext, RepositoryId = _repository },
            "context-repository" => new SavedContextRepository { TenantId = tenant, ContextId = _context, RepositoryId = _foreignRepository },
            _ => throw new InvalidOperationException()
        };
        db.Add(invalid);
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    [Fact]
    public async Task Credentials_do_not_define_repository_identity_and_name_changes_keep_it()
    {
        await using var db = _identity.TenantDb();
        var second = new ForgeConnection { ForgeConnectionId = Guid.NewGuid(), TenantId = _identity.Tenant,
            ForgeOrigin = "https://github.com", Name = "second", CredentialRef = _secret, BudgetScope = "test" };
        db.Add(second); db.RepositoryConnections.Add(new() { TenantId = _identity.Tenant, RepositoryId = _repository,
            ForgeConnectionId = second.ForgeConnectionId, Priority = 1 });
        var repository = await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); repository.CurrentName = "renamed/repository";
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(_repository, repository.RepositoryId); Assert.Equal(2, await db.RepositoryConnections.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        db.Repositories.Add(CatalogTestData.NewRepository(_identity.Tenant, repository.ExternalRepositoryId));
        var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(duplicate.InnerException).SqlState);
    }

    [Fact]
    public async Task Repository_ids_are_positive_concurrent_and_not_reused_after_rollback_or_deletion()
    {
        var batches = await Task.WhenAll(Enumerable.Range(0, 8).Select(async batch =>
        {
            await using var db = _identity.TenantDb();
            var repositories = Enumerable.Range(0, 5).Select(item => CatalogTestData.NewRepository(_identity.Tenant, $"allocation-{batch}-{item}")).ToArray();
            db.AddRange(repositories); await db.SaveChangesAsync(); return repositories.Select(x => x.RepositoryId).ToArray();
        }));
        var ids = batches.SelectMany(x => x).ToArray(); Assert.Equal(40, ids.Distinct().Count()); Assert.All(ids, id => Assert.True(id > 0));
        long rolledBack;
        await using (var db = _identity.TenantDb())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            var repository = CatalogTestData.NewRepository(_identity.Tenant, "rollback"); db.Add(repository); await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            rolledBack = repository.RepositoryId; await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }
        await using (var db = _identity.TenantDb())
        {
            var removed = await db.Repositories.SingleAsync(x => x.RepositoryId == ids.Max(), cancellationToken: TestContext.Current.CancellationToken);
            db.Remove(removed); await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using (var db = _identity.TenantDb())
        {
            var next = CatalogTestData.NewRepository(_identity.Tenant, "after-deletion"); db.Add(next); await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            Assert.True(next.RepositoryId > rolledBack); Assert.DoesNotContain(next.RepositoryId, ids);
            db.Add(new Repository { RepositoryId = ids.Max(), TenantId = _identity.Tenant,
                ForgeOrigin = "https://github.com", ExternalRepositoryId = "explicit-id" });
            var explicitId = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
            Assert.Equal("428C9", Assert.IsType<PostgresException>(explicitId.InnerException).SqlState);
        }
    }

    [Fact]
    public async Task Repository_identity_is_immutable_and_detached_writes_fail()
    {
        await using var db = _identity.TenantDb(); var repository = await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        repository.ExternalRepositoryId = "other";
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        db.ChangeTracker.Clear();
        db.Repositories.Update(new() { TenantId = _identity.Tenant, RepositoryId = _foreignRepository, CurrentName = "forged" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        await using var foreign = _identity.TenantDb(_identity.OtherTenant);
        Assert.Equal("corfedo/foreign", (await foreign.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).CurrentName);
    }

    [Fact]
    public async Task Runtime_credential_can_allocate_catalogue_identity_without_schema_authority()
    {
        var connection = await _identity.Database.CreateRuntimeConnectionAsync();
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create(connection),
            new() { Kind = DatabaseAccessKind.Tenant, TenantId = _identity.Tenant, ActorId = _identity.Actor });
        var repository = CatalogTestData.NewRepository(_identity.Tenant, "runtime-created"); db.Add(repository); await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.True(repository.RepositoryId > 0); Assert.Single(await db.SecretEnvelopes.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        await using var sql = new NpgsqlConnection(connection); await sql.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = sql.CreateCommand(); command.CommandText = "CREATE TABLE catalog.forbidden (id integer)";
        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task Typed_configuration_JSON_round_trips_and_revision_fences_edits()
    {
        await using var first = _identity.TenantDb(); await using var second = _identity.TenantDb();
        var current = await first.RepositoryIndexConfigurations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); var stale = await second.RepositoryIndexConfigurations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(new[] { ".git/**" }, current.Settings.ExcludeOverrides); Assert.Equal(new[] { "src/**" }, current.Settings.IncludeOverrides);
        Assert.Equal(1024, current.Settings.MaxFileBytes); Assert.True(current.Settings.DependenciesEnabled);
        current.Settings.ExcludeOverrides = ["generated/**"]; current.Revision++;
        await first.SaveChangesAsync(TestContext.Current.CancellationToken);
        stale.RefSelector = "refs/heads/other"; stale.Revision++;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync(TestContext.Current.CancellationToken));
        await using var check = _identity.TenantDb();
        var stored = await check.RepositoryIndexConfigurations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "generated/**" }, stored.Settings.ExcludeOverrides); Assert.Equal("HEAD", stored.RefSelector);
    }
}
