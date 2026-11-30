using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Security;
using Corfedo.Identity.SignIn;

namespace Corfedo.Features.Access.SignIn;

/// <summary>
/// Changes to who can sign in: activating, disabling and removing connections and the workspace's allowed set. Each is refused when
/// afterwards no active administrator could sign in.
/// </summary>
public sealed class SignInActivationHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, SecretStorage secrets,
    IssuerEgress egress, AuditLog audit, AuditSource source, TimeProvider time)
    : IOperationHandler<ActivateSignInConnectionRequest, ActivateSignInConnectionResponse>,
        IOperationHandler<DisableSignInConnectionRequest, DisableSignInConnectionResponse>,
        IOperationHandler<RemoveSignInConnectionRequest, RemoveSignInConnectionResponse>,
        IOperationHandler<SetAllowedSignInConnectionsRequest, SetAllowedSignInConnectionsResponse>
{
    private readonly SignInConnectionChanges _changes = new(db, caller, secrets, egress, audit, source, time);

    public async ValueTask<ActivateSignInConnectionResponse> Handle(ActivateSignInConnectionRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await SignInAdministration.BeginAsync(db, authorization, caller, cancellationToken);
        var result = await _changes.ActivateAsync(request.ConnectionId, request.ExpectedRevision, lockout: true, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async ValueTask<DisableSignInConnectionResponse> Handle(DisableSignInConnectionRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await SignInAdministration.BeginAsync(db, authorization, caller, cancellationToken);
        var result = await _changes.DisableAsync(request.ConnectionId, request.ExpectedRevision, lockout: true, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async ValueTask<RemoveSignInConnectionResponse> Handle(RemoveSignInConnectionRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await SignInAdministration.BeginAsync(db, authorization, caller, cancellationToken);
        var result = await _changes.RemoveAsync(request.ConnectionId, request.ExpectedRevision, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async ValueTask<SetAllowedSignInConnectionsResponse> Handle(SetAllowedSignInConnectionsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await SignInAdministration.BeginAsync(db, authorization, caller, cancellationToken);
        var result = await _changes.SetAllowedAsync(request, lockout: true, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }
}
