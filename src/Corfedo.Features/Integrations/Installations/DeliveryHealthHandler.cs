using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Installations;

/// <summary>
/// Reads an installation's delivery health from the channel's own records: live Socket Mode leases of its app, for a Slack app connected over
/// Socket Mode, when it last received a request of any kind, and its latest questions with what each led to
/// (<see cref="IntegrationQuestions"/>). Leases belong to no tenant; they are read only for the tenant's installation's app.
/// </summary>
public sealed class DeliveryHealthHandler(CorfedoDbContext db, TimeProvider time)
    : IOperationHandler<GetIntegrationDeliveryHealthRequest, GetIntegrationDeliveryHealthResponse>
{
    private const int Take = GetIntegrationDeliveryHealthRequest.MaximumEntries;

    public async ValueTask<GetIntegrationDeliveryHealthResponse> Handle(GetIntegrationDeliveryHealthRequest request, CancellationToken cancellationToken)
    {
        var installation = await db.IntegrationInstallations.AsNoTracking().SingleOrDefaultAsync(x => x.InstallationId == request.InstallationId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The integration does not exist.");
        var ingress = installation.Provider == IntegrationProvider.Slack
            ? await db.SlackApps.AsNoTracking().Where(x => x.AppId == installation.AppId).Select(x => (SlackAppIngress?)x.Ingress).SingleAsync(cancellationToken)
            : null;
        IntegrationSocketHealth? socket = null;
        if (ingress == SlackAppIngress.Socket)
            socket = new()
            {
                // Leases are timed by the database clock.
                Connections = await db.SlackSocketLeases.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess])
                    .CountAsync(x => x.AppId == installation.AppId && x.ExpiresAt > DateTimeOffset.UtcNow, cancellationToken)
            };

        return new()
        {
            Socket = socket,
            LastEventAt = await IntegrationQuestions.Records(db, installation.InstallationId).MaxAsync(x => (DateTimeOffset?)x.ReceivedAt, cancellationToken),
            Questions = await IntegrationQuestions.LatestAsync(db, time, installation, Take, cancellationToken)
        };
    }
}
