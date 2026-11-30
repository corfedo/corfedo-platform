using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Identity.ClientConnections;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Hosting;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace Corfedo.Identity.ApiKeys;

/// <summary>Creates an API key for actor <see cref="ActorId"/> of workspace <see cref="TenantId"/> with <see cref="PublicKey"/> (<c>api-key
/// create</c>).</summary>
[Operation("identity.api_keys.operator_create", PlatformRole.Operator)]
public sealed record OperatorCreateApiKey : ITenantSystemOperation<ApiKeyCreated>
{
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public required string Label { get; init; }
    public required IReadOnlyList<string> Capabilities { get; init; }
    public required ResourceKindSelection RepositorySelection { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public required ApiKeyPublicKey PublicKey { get; init; }
    public IReadOnlyList<string>? Networks { get; init; }
}

public sealed class OperatorCreateApiKeyHandler(CorfedoDbContext db, IOpenIddictApplicationManager applications, IOpenIddictAuthorizationManager authorizations,
    ApiKeyLimits limits, HostingOptions hosting, AuditLog audit, TimeProvider time) : IOperationHandler<OperatorCreateApiKey, ApiKeyCreated>
{
    public async ValueTask<ApiKeyCreated> Handle(OperatorCreateApiKey request, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var created = await ApiKeyProvisioning.CreateAsync(db, applications, authorizations, limits, hosting, audit,
            await OperatorApiKeys.SourceAsync(db, audit, "api-key create", ct),
            request.TenantId, request.ActorId, request.Label, request.Capabilities, request.RepositorySelection, request.PublicKey, request.ExpiresAt,
            request.Networks, time.GetUtcNow(), ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return created;
    }
}

/// <summary>
/// Replaces the public keys of API key <see cref="ClientConnectionId"/> of the bound workspace: keeps <see cref="RetainKeyIds"/> and adds
/// <see cref="AddPublicKeys"/> (<c>api-key set-keys</c>). The result names the key's client and API address for a key file.
/// </summary>
[Operation("identity.api_keys.operator_replace_keys", PlatformRole.Operator)]
public sealed record OperatorReplaceApiKeyKeys : ITenantSystemOperation<OperatorApiKeyKeys>
{
    public required Guid TenantId { get; init; }
    public required Guid ClientConnectionId { get; init; }
    public required IReadOnlyList<string> RetainKeyIds { get; init; }
    public required IReadOnlyList<ApiKeyPublicKey> AddPublicKeys { get; init; }
    public required long ExpectedRevision { get; init; }
}

public sealed record OperatorApiKeyKeys
{
    public required ReplaceApiKeyPublicKeysResponse Keys { get; init; }
    public required string ClientId { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public required Uri ApiBaseUri { get; init; }
}

public sealed class OperatorReplaceApiKeyKeysHandler(CorfedoDbContext db, IOpenIddictApplicationManager applications, ClientConnectionRevocation revocation,
    HostingOptions hosting, AuditLog audit, TimeProvider time) : IOperationHandler<OperatorReplaceApiKeyKeys, OperatorApiKeyKeys>
{
    public async ValueTask<OperatorApiKeyKeys> Handle(OperatorReplaceApiKeyKeys request, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var keys = await ApiKeyProvisioning.ReplaceKeysAsync(db, applications, revocation, request.ClientConnectionId, request.RetainKeyIds, request.AddPublicKeys,
            request.ExpectedRevision, audit, await OperatorApiKeys.SourceAsync(db, audit, "api-key set-keys", ct), time.GetUtcNow(), ct);
        var connection = await OperatorApiKeys.ConnectionAsync(db, request.ClientConnectionId, ct);
        var slug = await db.Tenants.Where(x => x.TenantId == connection.TenantId).Select(x => x.Slug).SingleAsync(ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new()
        {
            Keys = keys, ClientId = connection.ClientId, TenantId = connection.TenantId, ActorId = connection.ActorId, ApiBaseUri = hosting.WorkspaceOrigin(slug)
        };
    }
}

/// <summary>Revokes API key <see cref="ClientConnectionId"/> of the bound workspace at <see cref="ExpectedRevision"/> (<c>api-key
/// revoke</c>).</summary>
[Operation("identity.api_keys.operator_revoke", PlatformRole.Operator)]
public sealed record OperatorRevokeApiKey : ITenantSystemOperation<OperatorRevocation>
{
    public required Guid TenantId { get; init; }
    public required Guid ClientConnectionId { get; init; }
    public required long ExpectedRevision { get; init; }
}

/// <summary>A revocation's outcome: whether it revoked the connection now, and whether its authorization is still valid.</summary>
public sealed record OperatorRevocation
{
    public required Guid ClientConnectionId { get; init; }
    public required bool Revoked { get; init; }
    public required long Revision { get; init; }
    public required bool Valid { get; init; }
}

public sealed class OperatorRevokeApiKeyHandler(CorfedoDbContext db, IOpenIddictApplicationManager applications, ClientConnectionRevocation revocation,
    AuditLog audit) : IOperationHandler<OperatorRevokeApiKey, OperatorRevocation>
{
    public async ValueTask<OperatorRevocation> Handle(OperatorRevokeApiKey request, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var connection = await revocation.LockAsync(request.ClientConnectionId, ct);
        if (connection is not { Kind: ClientConnectionKind.ApiKey }) throw OperatorApiKeys.Missing();
        if (request.ExpectedRevision < 1 || request.ExpectedRevision != connection.Revision)
            throw new OperationFailure(FailureCode.RevisionChanged, "The API key changed. Read its status and retry.");
        var revoked = await ApiKeyProvisioning.RevokeLockedAsync(db, applications, revocation, connection,
            await OperatorApiKeys.SourceAsync(db, audit, "api-key revoke", ct), ConnectionRevocationCause.Requested, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new()
        {
            ClientConnectionId = connection.ClientConnectionId, Revoked = revoked, Revision = connection.Revision,
            Valid = await db.ValidAuthorizationIds().ContainsAsync(connection.AuthorizationId, ct)
        };
    }
}

/// <summary>API key <see cref="ClientConnectionId"/>, its key IDs and validity (<c>api-key status</c>); it reads no credential material.</summary>
[Operation("identity.api_keys.operator_get", PlatformRole.Operator)]
public sealed record OperatorGetApiKey : IInstallationOperation<OperatorApiKeyStatus>
{
    public required Guid ClientConnectionId { get; init; }
}

public sealed record OperatorApiKeyStatus
{
    public required Guid ClientConnectionId { get; init; }
    public required string ClientId { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public string? Label { get; init; }
    public required Guid CreatedByActorId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastUsedAt { get; init; }
    public DateTimeOffset? AbsoluteExpiresAt { get; init; }
    public required long Revision { get; init; }
    public required bool Valid { get; init; }
    public required IReadOnlyList<string?> KeyIds { get; init; }
    public IReadOnlyList<string>? Networks { get; init; }
}

public sealed class OperatorGetApiKeyHandler(CorfedoDbContext db, IOpenIddictApplicationManager applications) : IOperationHandler<OperatorGetApiKey, OperatorApiKeyStatus>
{
    public async ValueTask<OperatorApiKeyStatus> Handle(OperatorGetApiKey request, CancellationToken ct)
    {
        var connection = await OperatorApiKeys.ConnectionAsync(db, request.ClientConnectionId, ct);
        var application = await applications.FindByClientIdAsync(connection.ClientId, ct) ?? throw new OperationFailure(FailureCode.NotFound, "The application does not exist.");
        var keys = await applications.GetJsonWebKeySetAsync(application, ct);
        return new()
        {
            ClientConnectionId = connection.ClientConnectionId, ClientId = connection.ClientId, TenantId = connection.TenantId, ActorId = connection.ActorId,
            Label = connection.Label, CreatedByActorId = connection.CreatedByActorId, CreatedAt = connection.CreatedAt, LastUsedAt = connection.LastUsedAt,
            AbsoluteExpiresAt = connection.AbsoluteExpiresAt, Revision = connection.Revision,
            Valid = await db.ValidAuthorizationIds().ContainsAsync(connection.AuthorizationId, ct), KeyIds = keys!.Keys.Select(x => x.Kid).ToArray(),
            Networks = connection.AllowedNetworks is { } networks ? NetworkAllowlists.Format(networks) : null
        };
    }
}

internal static class OperatorApiKeys
{
    // Operator commands are attributed to the system actor and named by the command; each change takes the tenant of the row it changes.
    public static async Task<AuditSource> SourceAsync(CorfedoDbContext db, AuditLog audit, string command, CancellationToken ct) =>
        AuditSource.Operator(await audit.SystemActorAsync(db, ct), command);

    public static async Task<ClientConnection> ConnectionAsync(CorfedoDbContext db, Guid id, CancellationToken ct) =>
        await db.ClientConnectionsInScope().SingleOrDefaultAsync(x => x.ClientConnectionId == id && x.Kind == ClientConnectionKind.ApiKey, ct)
            ?? throw Missing();

    public static OperationFailure Missing() => new(FailureCode.NotFound, "The API key does not exist.");
}
