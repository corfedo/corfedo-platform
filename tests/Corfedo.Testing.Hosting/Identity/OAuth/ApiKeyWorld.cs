using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Corfedo.Identity.ApiKeys;
using Corfedo.Identity.ClientConnections;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;

namespace Corfedo.Testing.Hosting.Identity.OAuth;

public static class ApiKeyWorld
{
    public static async Task<Guid> AddServiceAccountAsync(OAuthWorld world, Guid tenant, string name)
    {
        var actor = Guid.NewGuid();
        await using var db = world.Identity.SystemDb();
        db.AddRange(new Actor { ActorId = actor, Kind = ActorKind.ServiceAccount },
            new TenantMembership { TenantId = tenant, ActorId = actor },
            new ServiceAccount { ActorId = actor, TenantId = tenant, Name = name, CreatedByActorId = world.SystemActor, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        return actor;
    }

    public static async Task<ApiKeyCreated> CreateAsync(OAuthWorld world, string label, Guid tenant, ApiKeySigningKey key,
        Guid? actor = null, ResourceKindSelection? selection = null, DateTimeOffset? expiresAt = null, IReadOnlyList<string>? capabilities = null,
        IReadOnlyList<string>? networks = null)
    {
        actor ??= await AddServiceAccountAsync(world, tenant, label);
        return await world.OperatorServicesAsync(async services =>
        {
            var db = services.GetRequiredService<CorfedoDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var result = await ApiKeyProvisioning.CreateAsync(db, services.GetRequiredService<IOpenIddictApplicationManager>(),
                services.GetRequiredService<IOpenIddictAuthorizationManager>(), world.Settings().ApiKeys, OAuthWorld.Hosting,
                services.GetRequiredService<AuditLog>(), world.Operator("api-key create"), tenant, actor.Value, label, capabilities ?? [ClientScopes.RepositoriesCodeRead], selection ?? ResourceKindSelection.All,
                key.Public, expiresAt, networks, DateTimeOffset.UtcNow, default);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return result;
        });
    }

    public static Task<ReplaceApiKeyPublicKeysResponse> ReplaceAsync(OAuthWorld world, Guid connection, IReadOnlyList<string> retainKeyIds, params ApiKeySigningKey[] keys) =>
        world.OperatorServicesAsync(async services =>
        {
            var db = services.GetRequiredService<CorfedoDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var revision = await db.ClientConnectionsInScope().Where(x => x.ClientConnectionId == connection).Select(x => x.Revision).SingleAsync();
            var result = await ApiKeyProvisioning.ReplaceKeysAsync(db, services.GetRequiredService<IOpenIddictApplicationManager>(),
                services.GetRequiredService<ClientConnectionRevocation>(), connection, retainKeyIds, keys.Select(x => x.Public).ToArray(), revision,
                services.GetRequiredService<AuditLog>(), world.Operator("api-key set-keys"), DateTimeOffset.UtcNow, default);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return result;
        });

    public static Task<bool> RevokeAsync(OAuthWorld world, Guid connection) => world.OperatorServicesAsync(async services =>
    {
        var db = services.GetRequiredService<CorfedoDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var revocation = services.GetRequiredService<ClientConnectionRevocation>();
        var locked = await revocation.LockAsync(connection, default) ?? throw new InvalidOperationException("Missing API key.");
        var result = await ApiKeyProvisioning.RevokeLockedAsync(db, services.GetRequiredService<IOpenIddictApplicationManager>(),
            revocation, locked, world.Operator("api-key revoke"), ConnectionRevocationCause.Requested, default);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return result;
    });
}
