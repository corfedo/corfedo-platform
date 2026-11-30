using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Channel.Integrations.Inbound;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Integrations.Installations;

/// <summary>
/// Records as why a question went unanswered that its installation is not eligible, with the reason from the installation's state and its
/// app's as stored now. Invoked for the installation's tenant.
/// </summary>
[Operation("integrations.installations.record_ineligible", PlatformRole.Integrations)]
public sealed record RecordIneligible : ITenantSystemOperation<Unit>
{
    public required Guid TenantId { get; init; }
    public required Guid InboundId { get; init; }
    public required Guid InstallationId { get; init; }
}

public sealed class RecordIneligibleHandler(CorfedoDbContext db, TimeProvider time) : IOperationHandler<RecordIneligible, Unit>
{
    public async ValueTask<Unit> Handle(RecordIneligible request, CancellationToken cancellationToken)
    {
        var state = await (from i in db.AcrossTenants(db.IntegrationInstallations).AsNoTracking()
                           join a in db.AcrossTenants(db.IntegrationApps).AsNoTracking() on i.AppId equals a.AppId
                           where i.InstallationId == request.InstallationId
                           select new { Installation = i.State, App = a.State }).SingleAsync(cancellationToken);
        var reason = state.Installation switch
        {
            IntegrationInstallationState.Suspended => IntegrationUnansweredReason.InstallationSuspended,
            IntegrationInstallationState.ReauthorizationRequired => IntegrationUnansweredReason.ReauthorizationRequired,
            IntegrationInstallationState.Active when state.App != IntegrationAppState.Ready => IntegrationUnansweredReason.AppDisabled,
            _ => IntegrationUnansweredReason.InstallationInactive
        };
        await UnansweredRecords.RecordAsync(db, request.InboundId, reason, time.GetUtcNow(), cancellationToken);
        return default;
    }
}
