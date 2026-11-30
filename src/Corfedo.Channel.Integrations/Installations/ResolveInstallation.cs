using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Integrations.Installations;

/// <summary>The app's installation in a provider workspace that is not uninstalled, in any tenant; null when there is none. Invoked unbound.</summary>
[Operation("integrations.installations.resolve", PlatformRole.Integrations)]
public sealed record ResolveInstallation : IInstallationOperation<IntegrationInstallation?>
{
    public required Guid AppId { get; init; }
    public required string ExternalWorkspaceId { get; init; }
}

public sealed class ResolveInstallationHandler(CorfedoDbContext db) : IOperationHandler<ResolveInstallation, IntegrationInstallation?>
{
    public async ValueTask<IntegrationInstallation?> Handle(ResolveInstallation request, CancellationToken cancellationToken) =>
        await db.AcrossTenants(db.IntegrationInstallations).AsNoTracking()
            .SingleOrDefaultAsync(x => x.AppId == request.AppId && x.ExternalWorkspaceId == request.ExternalWorkspaceId
                && x.State != IntegrationInstallationState.Uninstalled, cancellationToken);
}
