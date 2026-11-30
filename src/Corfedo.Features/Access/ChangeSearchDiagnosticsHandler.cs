using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Settings;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;

namespace Corfedo.Features.Access;

/// <summary>Changes who may request search diagnostics.</summary>
public sealed class ChangeSearchDiagnosticsHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation,
    TenantSettingsWriter settings)
    : IOperationHandler<ChangeSearchDiagnosticsRequest, ChangeSearchDiagnosticsResponse>
{
    public async ValueTask<ChangeSearchDiagnosticsResponse> Handle(ChangeSearchDiagnosticsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Holds the caller's permissions steady until commit.
        await TenantAccessLock.AcquireSharedAsync(db, invocation.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var setting = (SearchDiagnosticsVisibility)request.Setting;
        await settings.ChangeAsync(AuditActions.SearchDiagnosticsChanged, state =>
        {
            if (state.SearchDiagnostics == setting) return null;
            var from = state.SearchDiagnostics;
            state.SearchDiagnostics = setting;
            return (AuditNames.Of(from), AuditNames.Of(setting));
        }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Setting = request.Setting };
    }
}
