using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Features.Repositories;
using Corfedo.Features.Settings;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;

namespace Corfedo.Features.Access;

/// <summary>
/// Changes the workspace's stored credential masking choice. The rebuild reconciler rebuilds repositories whose builds have another effective
/// value; turning masking off fails while the installation forces it on.
/// </summary>
public sealed class ChangeCredentialMaskingHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation,
    TenantSettingsWriter settings, RepositoryOptions options)
    : IOperationHandler<ChangeCredentialMaskingRequest, ChangeCredentialMaskingResponse>
{
    public async ValueTask<ChangeCredentialMaskingResponse> Handle(ChangeCredentialMaskingRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Holds the caller's permissions steady until commit.
        await TenantAccessLock.AcquireSharedAsync(db, invocation.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (!request.Enabled && options.CredentialMasking == CredentialMaskingCeiling.Always)
            throw new OperationFailure(FailureCode.FailedPrecondition, "Your installation requires credential masking.");
        await settings.ChangeAsync(AuditActions.CredentialMaskingChanged, state =>
        {
            if (state.MaskCredentials == request.Enabled) return null;
            state.MaskCredentials = request.Enabled;
            return (Name(!request.Enabled), Name(request.Enabled));
        }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Enabled = request.Enabled };
    }

    private static string Name(bool enabled) => enabled ? "on" : "off";
}
