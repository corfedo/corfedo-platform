using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Installations;

public sealed class InstallationReadHandlers(CorfedoDbContext db, IApplicationAccess authorization, TimeProvider time)
    : IOperationHandler<ListIntegrationInstallationsRequest, ListIntegrationInstallationsResponse>,
        IOperationHandler<GetIntegrationInstallationRequest, GetIntegrationInstallationResponse>
{
    public async ValueTask<ListIntegrationInstallationsResponse> Handle(ListIntegrationInstallationsRequest request, CancellationToken cancellationToken)
    {
        var installations = await (from i in db.IntegrationInstallations.AsNoTracking()
                                   join a in db.IntegrationApps.AsNoTracking() on i.AppId equals a.AppId
                                   where (i.State == IntegrationInstallationState.Uninstalled) == request.Uninstalled
                                   orderby i.InstalledAt descending, i.InstallationId
                                   select new { i, a }).Take(ListIntegrationInstallationsRequest.MaximumInstallations).ToListAsync(cancellationToken);
        var summaries = new List<IntegrationInstallationSummary>(installations.Count);
        foreach (var x in installations)
            summaries.Add(InstallationViews.Summary(x.i, x.a, await IntegrationQuestions.HealthAsync(db, time, x.i, x.a, cancellationToken)));
        return new() { Installations = summaries };
    }

    public async ValueTask<GetIntegrationInstallationResponse> Handle(GetIntegrationInstallationRequest request, CancellationToken cancellationToken)
    {
        var installation = await db.IntegrationInstallations.AsNoTracking().SingleOrDefaultAsync(x => x.InstallationId == request.InstallationId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The integration does not exist.");
        return new() { Installation = await InstallationViews.DetailAsync(db, authorization, time, installation, cancellationToken) };
    }
}
