using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Identity.ApiKeys;
using Corfedo.Identity.OAuth.Issuer;
using Corfedo.Runtime.Audit;

namespace Corfedo.Identity.ClientConnections;

/// <summary>
/// Revokes client connection <see cref="ClientConnectionId"/> of the bound workspace at <see cref="ExpectedRevision"/> (<c>oauth-connection
/// revoke</c>).
/// </summary>
[Operation("identity.client_connections.operator_revoke", PlatformRole.Operator)]
public sealed record OperatorRevokeClientConnection : ITenantSystemOperation<OperatorRevocation>
{
    public required Guid TenantId { get; init; }
    public required Guid ClientConnectionId { get; init; }
    public required long ExpectedRevision { get; init; }
}

public sealed class OperatorRevokeClientConnectionHandler(CorfedoDbContext db, ClientConnectionRevocation revocation, ClientRegistry registry, AuditLog audit)
    : IOperationHandler<OperatorRevokeClientConnection, OperatorRevocation>
{
    public async ValueTask<OperatorRevocation> Handle(OperatorRevokeClientConnection request, CancellationToken ct)
    {
        var revoked = await revocation.RevokeAsync(request.ClientConnectionId,
            AuditSource.Operator(await audit.SystemActorAsync(db, ct), "oauth-connection revoke"), ConnectionRevocationCause.Requested, request.ExpectedRevision, ct);
        var status = await registry.ConnectionStatusAsync(request.ClientConnectionId, ct) ?? throw Missing();
        return new() { ClientConnectionId = status.ClientConnectionId, Revoked = revoked, Revision = status.Revision, Valid = status.Valid };
    }

    private static OperationFailure Missing() => new(FailureCode.NotFound, "The connection does not exist.");
}

/// <summary>Client connection <see cref="ClientConnectionId"/>, its revision and validity (<c>oauth-connection status</c>).</summary>
[Operation("identity.client_connections.operator_get", PlatformRole.Operator)]
public sealed record OperatorGetClientConnection : IInstallationOperation<ClientConnectionStatus>
{
    public required Guid ClientConnectionId { get; init; }
}

public sealed class OperatorGetClientConnectionHandler(ClientRegistry registry) : IOperationHandler<OperatorGetClientConnection, ClientConnectionStatus>
{
    public async ValueTask<ClientConnectionStatus> Handle(OperatorGetClientConnection request, CancellationToken ct) =>
        await registry.ConnectionStatusAsync(request.ClientConnectionId, ct) ?? throw new OperationFailure(FailureCode.NotFound, "The connection does not exist.");
}
