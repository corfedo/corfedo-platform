using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Features.Settings;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;

namespace Corfedo.Features.Access;

/// <summary>Changes whether holders of AuditRead see the network addresses of audit entries.</summary>
public sealed class ChangeNetworkAddressesHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation,
    TenantSettingsWriter settings)
    : IOperationHandler<ChangeNetworkAddressesRequest, ChangeNetworkAddressesResponse>
{
    public async ValueTask<ChangeNetworkAddressesResponse> Handle(ChangeNetworkAddressesRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Holds the caller's permissions steady until commit.
        await TenantAccessLock.AcquireSharedAsync(db, invocation.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        await settings.ChangeAsync(AuditActions.NetworkAddressesChanged, state =>
        {
            if (state.ShowNetworkAddresses == request.Show) return null;
            state.ShowNetworkAddresses = request.Show;
            return (Name(!request.Show), Name(request.Show));
        }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Show = request.Show };
    }

    private static string Name(bool show) => show ? "shown" : "hidden";
}
