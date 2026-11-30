using Corfedo.Testing.Postgres;
using System.Security.Cryptography;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Testing.Identity;

public sealed class IdentityFixture : IAsyncDisposable
{
    public PostgresDatabase Database { get; private set; } = null!;
    /// <summary>The product secret key of the Control hosts over this database, so each reads the engine generations another persisted.</summary>
    public const string EngineKeyId = "engine-fixture";
    public byte[] EngineKey { get; } = RandomNumberGenerator.GetBytes(32);
    public SecretEncryption EngineEncryption => _engineEncryption ??= new(EngineKeyId, new Dictionary<string, byte[]> { [EngineKeyId] = EngineKey });
    private SecretEncryption? _engineEncryption;
    public Guid Tenant { get; } = Guid.NewGuid();
    public Guid OtherTenant { get; } = Guid.NewGuid();
    public Guid Actor { get; } = Guid.NewGuid();
    public Guid OtherActor { get; } = Guid.NewGuid();
    /// <summary>The installation's system actor, which setup operations are invoked as.</summary>
    public Guid SystemActor { get; } = Guid.NewGuid();
    public Guid Session { get; } = Guid.NewGuid();
    public Guid Connection { get; } = Guid.NewGuid();
    /// <summary>A second connection of <see cref="Tenant"/> on another issuer, outside the allowed set.</summary>
    public Guid OtherConnection { get; } = Guid.NewGuid();
    /// <summary><see cref="OtherTenant"/>'s connection on the issuer of <see cref="Connection"/>.</summary>
    public Guid OtherTenantConnection { get; } = Guid.NewGuid();
    public const string Issuer = "https://issuer.example.test";
    public Guid Group { get; } = Guid.NewGuid();
    public TimeProvider Clock { get; set; } = TimeProvider.System;
    /// <summary>The key id and key the fixture encrypts its sign-in secrets with.</summary>
    public const string SecretKeyId = "fixture";
    public byte[] SecretKey { get; } = RandomNumberGenerator.GetBytes(32);
    private readonly SecretEncryption _encryption;

    private IdentityFixture() => _encryption = new(SecretKeyId, new Dictionary<string, byte[]> { [SecretKeyId] = SecretKey.ToArray() });
    public InvocationAuthority Authority => new() { Selection = Corfedo.Contracts.Authorization.ResourceSelection.All, ContinuityId = Session, Permissions = Corfedo.Contracts.Authorization.DelegatedPermissions.ActiveAll, ValidUntil = Clock.GetUtcNow().AddSeconds(30), ActorId = Actor, TenantId = Tenant, Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser, CredentialReference = Session } };
    public CorfedoDbContext SystemDb() => new(ProductDatabaseOptions.Create(Database.ConnectionString), new() { Kind = DatabaseAccessKind.System });
    public CorfedoDbContext TenantDb(Guid? tenant = null) => new(ProductDatabaseOptions.Create(Database.ConnectionString),
        new() { Kind = DatabaseAccessKind.Tenant, TenantId = tenant ?? Tenant, ActorId = Actor });
    public static async Task<IdentityFixture> CreateAsync(ActorKind actorKind = ActorKind.User)
    {
        var f = new IdentityFixture { Database = await PostgresDatabase.CreateAsync() };
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await using var db = f.SystemDb();
            var secrets = new SecretStorage(db, f._encryption);
            db.AddRange(new Tenant { TenantId = f.Tenant, Name = "A", Slug = "tenant-a" }, new Tenant { TenantId = f.OtherTenant, Name = "B", Slug = "tenant-b" },
                new TenantSlug { Slug = "tenant-a", TenantId = f.Tenant, CreatedAt = DateTimeOffset.UtcNow },
                new TenantSlug { Slug = "tenant-b", TenantId = f.OtherTenant, CreatedAt = DateTimeOffset.UtcNow },
                new Actor { ActorId = f.Actor, Kind = actorKind }, new Actor { ActorId = f.OtherActor },
                new TenantMembership { TenantId = f.Tenant, ActorId = f.Actor }, new TenantMembership { TenantId = f.OtherTenant, ActorId = f.Actor },
                new TenantAccessState { TenantId = f.Tenant }, new TenantAccessState { TenantId = f.OtherTenant },
                new Group { GroupId = f.Group, TenantId = f.Tenant }, new GroupMember { TenantId = f.Tenant, GroupId = f.Group, ActorId = f.Actor },
                new AuthenticationSession { SessionId = f.Session, ActorId = f.Actor, ConnectionId = f.Connection, TenantId = f.Tenant, ActorSecurityRevision = 1, IdentityRevision = 1, CredentialRevision = 1,
                    CreatedAt = DateTimeOffset.UtcNow.AddHours(-2), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) },
                new Actor { ActorId = f.SystemActor, Kind = ActorKind.System },
                new Installation { SingleTenant = false, DefaultTenantId = f.Tenant, SetupCompletedAt = DateTimeOffset.UtcNow });
            SignInConnectionSeed.Add(db, secrets, f.Tenant, f.Connection, Issuer, "web");
            SignInConnectionSeed.Add(db, secrets, f.Tenant, f.OtherConnection, "https://other.example.test", "web", allowed: false, name: "Other");
            SignInConnectionSeed.Add(db, secrets, f.OtherTenant, f.OtherTenantConnection, Issuer, "web");
            await db.SaveChangesAsync(timeout.Token);
            return f;
        }
        catch { await f.DisposeAsync(); throw; }
    }
    /// <summary>
    /// Stages a connection of <paramref name="tenant"/> on <paramref name="issuer"/>, by default the fixture issuer and in the allowed set; sessions
    /// on the tenant's host go through an allowed one.
    /// </summary>
    public Guid AddConnection(CorfedoDbContext db, Guid tenant, string issuer = Issuer, string clientId = "web", bool allowed = true, string name = "Sign in")
    {
        var connection = Guid.NewGuid();
        SignInConnectionSeed.Add(db, new SecretStorage(db, _encryption), tenant, connection, issuer, clientId, allowed: allowed, name: name);
        return connection;
    }

    /// <summary>The connection a session on the tenant's host signs in through: the first of its allowed set.</summary>
    public async Task<Guid> ConnectionOfAsync(Guid tenant)
    {
        await using var db = SystemDb();
        return await db.TenantSignInConnections.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation]).Where(x => x.TenantId == tenant)
            .OrderByDescending(x => x.Preferred).ThenBy(x => x.ConnectionId).Select(x => x.ConnectionId).FirstAsync();
    }

    public async ValueTask DisposeAsync() { _engineEncryption?.Dispose(); _encryption.Dispose(); await Database.DisposeAsync(); }
}
