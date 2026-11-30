using Corfedo.Testing.Postgres;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Runtime.Tests.Security;

[Trait("Category", "Integration")]
public sealed class AuthenticationStorageTests
{
    [Fact]
    public async Task Typed_OIDC_arrays_and_installation_secret_are_persisted_in_one_caller_commit()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await using var db = Open(database, DatabaseAccessKind.System);
        using var encryption = Keys();
        var storage = new SecretStorage(db, encryption);
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(new() { TenantId = tenantId, Name = "A", Slug = "tenant-a" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var secret = storage.AddInstallation("oidc-client", "client-secret"u8);
        var connection = new SignInConnection { TenantId = tenantId, ConnectionId = Guid.NewGuid(), ManagedKey = "generic", Name = "Generic provider",
            State = SignInConnectionState.Enabled, WorkingRevision = 1, LastConfigurationRevision = 1, CreatedAt = DateTimeOffset.UtcNow };
        db.SignInConnections.Add(connection);
        db.SignInConnectionRevisions.Add(new() { TenantId = tenantId, ConnectionId = connection.ConnectionId, Revision = 1, Issuer = "https://issuer.example.test",
            ClientId = "web", InstallationSecretId = secret, Scopes = ["openid", "email"], CreatedAt = DateTimeOffset.UtcNow,
            AdmissionConditions = [new() { Claim = "groups", Kind = SignInConditionKind.Contains, Value = "staff" }] });
        await using (var observer = Open(database, DatabaseAccessKind.System))
            Assert.Empty(await observer.SignInConnectionRevisions.IgnoreQueryFilters().ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();
        var read = await db.SignInConnectionRevisions.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation])
            .SingleAsync(x => x.Scopes.Contains("email"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["openid", "email"], read.Scopes);
        Assert.Equal("staff", Assert.Single(read.AdmissionConditions).Value);
        Assert.Equal("client-secret", Encoding.UTF8.GetString(await storage.ReadInstallationAsync(secret, "oidc-client", TestContext.Current.CancellationToken)));
        Assert.NotEqual("client-secret"u8.ToArray(), (await db.InstallationSecrets.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Ciphertext);
        await using var identity = Open(database, DatabaseAccessKind.Identity);
        Assert.Empty(await identity.InstallationSecrets.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        await using var tenant = Open(database, DatabaseAccessKind.Tenant, Guid.NewGuid());
        Assert.Empty(await tenant.SignInConnections.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await tenant.InstallationSecrets.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Tenant_secret_reads_are_isolated_and_encryption_authenticates_identity_owner_and_purpose()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        await using (var system = Open(database, DatabaseAccessKind.System))
        {
            system.Tenants.AddRange(new() { TenantId = a, Name = "A", Slug = "tenant-a" }, new() { TenantId = b, Name = "B", Slug = "tenant-b" });
            await system.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        using var encryption = Keys();
        await using var db = Open(database, DatabaseAccessKind.Tenant, a);
        var storage = new SecretStorage(db, encryption);
        var id = storage.AddTenant(a, "forge-token", "token"u8);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.Equal("token"u8.ToArray(), await storage.ReadTenantAsync(id, "forge-token", TestContext.Current.CancellationToken));
        await using var other = Open(database, DatabaseAccessKind.Tenant, b);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new SecretStorage(other, encryption).ReadTenantAsync(id, "forge-token", TestContext.Current.CancellationToken));
        var row = await db.SecretEnvelopes.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        var ciphertext = new EncryptedSecret { KeyId = row.KeyId, Nonce = row.Nonce, Ciphertext = row.Ciphertext, Tag = row.Tag };
        Assert.Throws<AuthenticationTagMismatchException>(() => encryption.Decrypt(id, b, row.Purpose, ciphertext));
        Assert.Throws<AuthenticationTagMismatchException>(() => encryption.Decrypt(Guid.NewGuid(), a, row.Purpose, ciphertext));
        Assert.Throws<AuthenticationTagMismatchException>(() => encryption.Decrypt(id, a, "other-purpose", ciphertext));
        Assert.Throws<AuthenticationTagMismatchException>(() => encryption.Decrypt(id, null, row.Purpose, ciphertext));
    }

    [Fact]
    public async Task External_identity_uniqueness_and_same_tenant_grant_FKs_are_relational_constraints()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await using var db = Open(database, DatabaseAccessKind.System);
        var actor = Guid.NewGuid(); var another = Guid.NewGuid(); var a = Guid.NewGuid(); var b = Guid.NewGuid(); var group = Guid.NewGuid();
        db.AddRange(new Actor { ActorId = actor }, new Actor { ActorId = another },
            new Tenant { TenantId = a, Slug = "tenant-a" }, new Tenant { TenantId = b, Slug = "tenant-b" }, new Group { GroupId = group, TenantId = a });
        db.ExternalIdentities.Add(new() { Issuer = "https://issuer.example.test", Subject = "subject", ActorId = actor });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken); db.ChangeTracker.Clear();
        db.ExternalIdentities.Add(new() { Issuer = "https://issuer.example.test", Subject = "subject", ActorId = another });
        var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(duplicate.InnerException).SqlState);
        db.ChangeTracker.Clear();
        db.GroupGrants.Add(new() { TenantId = b, GroupId = group, Role = TenantRole.AccessManager });
        var foreign = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(foreign.InnerException).SqlState);
    }

    [Fact]
    public void Key_material_is_copied_and_old_keys_can_decrypt_after_rotation()
    {
        var first = RandomNumberGenerator.GetBytes(32); var oldKey = first.ToArray();
        var id = Guid.NewGuid();
        using var old = new SecretEncryption("old", new Dictionary<string, byte[]> { ["old"] = first });
        CryptographicOperations.ZeroMemory(first);
        var secret = old.Encrypt(id, null, "oidc-client", "secret"u8);
        using var rotated = new SecretEncryption("new", new Dictionary<string, byte[]> { ["old"] = oldKey, ["new"] = RandomNumberGenerator.GetBytes(32) });
        Assert.Equal("secret"u8.ToArray(), rotated.Decrypt(id, null, "oidc-client", secret));
        Assert.Equal("new", rotated.Encrypt(id, null, "oidc-client", "secret"u8).KeyId);
    }

    private static SecretEncryption Keys() => new("test-key", new Dictionary<string, byte[]> { ["test-key"] = RandomNumberGenerator.GetBytes(32) });
    private static CorfedoDbContext Open(PostgresDatabase database, DatabaseAccessKind kind, Guid? tenant = null) =>
        new(ProductDatabaseOptions.Create(database.ConnectionString), new() { Kind = kind, TenantId = tenant,
            ActorId = kind == DatabaseAccessKind.Tenant ? Guid.NewGuid() : null });
}
