using Corfedo.Data.Context;
using Corfedo.Data.Entities.OAuth;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.OAuth.Issuer;

/// <summary>Operator reads of client connections over the caller's context. Clients themselves are resolved from metadata documents.</summary>
public sealed class ClientRegistry(CorfedoDbContext db)
{
    public async Task<ClientConnectionStatus?> ConnectionStatusAsync(Guid clientConnectionId, CancellationToken cancellationToken) =>
        await db.ClientConnectionsInScope().AsNoTracking().Where(x => x.ClientConnectionId == clientConnectionId)
            .Select(x => new ClientConnectionStatus { ClientConnectionId = x.ClientConnectionId, TenantId = x.TenantId, ActorId = x.ActorId, Kind = x.Kind,
                Revision = x.Revision, Valid = db.ValidAuthorizationIds().Contains(x.AuthorizationId) })
            .SingleOrDefaultAsync(cancellationToken);
}

public sealed record ClientConnectionStatus
{
    public required Guid ClientConnectionId { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public required ClientConnectionKind Kind { get; init; }
    public required long Revision { get; init; }
    public required bool Valid { get; init; }
}

