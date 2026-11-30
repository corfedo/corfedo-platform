using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;

namespace Corfedo.Testing.Hosting.Access;

/// <summary>Seeds independent client connections with valid framework authorizations and tokens through the installation scope.</summary>
public static class ClientConnectionSeed
{
    public const string Client = "native-client";
    public static readonly string Resource = Corfedo.Testing.Hosting.Identity.OAuth.OAuthWorld.ApiUri.AbsoluteUri;

    public sealed record Seeded(Guid ConnectionId, Guid AuthorizationId, Guid TenantId, Guid ActorId);

    public static async Task RegisterAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        if (!await db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>().AnyAsync(x => x.ClientId == Client))
        {
            db.Add(new OpenIddictEntityFrameworkCoreApplication<Guid> { ClientId = Client, ClientType = "public", DisplayName = "Native client" });
            await db.SaveChangesAsync();
        }
    }

    public static async Task<Seeded> ConnectionAsync(IdentityFixture fixture, Guid actor, Guid? tenant = null, ClientConnectionKind kind = ClientConnectionKind.Interactive, IReadOnlyList<long>? repositories = null, Guid? upstream = null,
        long credentialRevision = 1)
    {
        var tenantId = tenant ?? fixture.Tenant;
        var seeded = new Seeded(Guid.NewGuid(), Guid.NewGuid(), tenantId, actor);
        var now = DateTimeOffset.UtcNow;
        await using var db = fixture.SystemDb();
        var authorization = new OpenIddictEntityFrameworkCoreAuthorization<Guid>
        {
            Id = seeded.AuthorizationId, Status = "valid", Type = "permanent", Subject = actor.ToString("D"), CreationDate = now.UtcDateTime,
            Scopes = "[\"corfedo:repositories:code:read\"]"
        };
        db.Add(authorization);
        foreach (var type in new[] { "access_token", "refresh_token" })
            db.Add(new OpenIddictEntityFrameworkCoreToken<Guid>
            {
                Id = Guid.NewGuid(), Authorization = authorization, Status = "valid", Type = type, Subject = actor.ToString("D"),
                CreationDate = now.UtcDateTime, ExpirationDate = now.AddHours(1).UtcDateTime
            });
        db.ClientConnections.Add(new()
        {
            ClientConnectionId = seeded.ConnectionId, AuthorizationId = seeded.AuthorizationId, TenantId = tenantId, ActorId = actor,
            RepositorySelection = repositories is null ? RepositorySelectionMode.All : RepositorySelectionMode.Only,
            ClientId = kind == ClientConnectionKind.ApiKey ? "ck_" + Guid.NewGuid().ToString("N") : Client, Resource = Resource, Kind = kind,
            Label = kind == ClientConnectionKind.ApiKey ? "Test key" : null, CreatedByActorId = actor, CapabilityCeiling = ["corfedo:repositories:code:read"], CreatedAt = now,
            AbsoluteExpiresAt = now.AddDays(30), AuthenticatedAt = now, AuthenticationExpiresAt = now.AddHours(24), UpstreamConnectionId = upstream,
            UpstreamIdentityRevision = upstream is null ? null : 1, CredentialRevision = credentialRevision
        });
        if (repositories is not null)
            db.ClientConnectionRepositories.AddRange(repositories.Select(id => new ClientConnectionRepository
            { TenantId = tenantId, ClientConnectionId = seeded.ConnectionId, RepositoryId = id }));
        await db.SaveChangesAsync();
        return seeded;
    }

    public static InvocationAuthority MemberAuthority(IdentityFixture fixture) =>
        fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() };

    public static async Task<(string Authorization, string[] Tokens)> StatusAsync(IdentityFixture fixture, Guid authorizationId)
    {
        await using var db = fixture.SystemDb();
        var authorization = await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == authorizationId);
        var tokens = await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Authorization!.Id == authorizationId).Select(x => x.Status!).ToArrayAsync();
        return (authorization.Status!, tokens);
    }
}
