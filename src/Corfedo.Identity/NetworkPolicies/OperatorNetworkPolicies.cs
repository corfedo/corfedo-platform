using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.NetworkPolicies;

/// <summary>The network allowlist of workspace <see cref="TenantId"/> (<c>network-policy status</c>).</summary>
[Operation("identity.network_policy.operator_get", PlatformRole.Operator)]
public sealed record OperatorGetNetworkPolicy : ITenantSystemOperation<NetworkPolicyView>
{
    public required Guid TenantId { get; init; }
}

public sealed class OperatorGetNetworkPolicyHandler(CorfedoDbContext db) : IOperationHandler<OperatorGetNetworkPolicy, NetworkPolicyView>
{
    public async ValueTask<NetworkPolicyView> Handle(OperatorGetNetworkPolicy request, CancellationToken ct)
    {
        if (!await db.Tenants.AnyAsync(x => x.TenantId == request.TenantId, ct))
            throw new OperationFailure(FailureCode.NotFound, "The tenant does not exist.");
        return NetworkPolicyMutation.View(await db.NetworkPolicies.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == request.TenantId, ct));
    }
}

/// <summary>
/// Removes the network allowlist of workspace <see cref="TenantId"/> at <see cref="ExpectedRevision"/> (<c>network-policy clear</c>): lockout
/// recovery when no administrator can reach the workspace to change it.
/// </summary>
[Operation("identity.network_policy.operator_clear", PlatformRole.Operator)]
public sealed record OperatorClearNetworkPolicy : ITenantSystemOperation<Unit>
{
    public required Guid TenantId { get; init; }
    public required long ExpectedRevision { get; init; }
}

public sealed class OperatorClearNetworkPolicyHandler(CorfedoDbContext db, AuditLog audit) : IOperationHandler<OperatorClearNetworkPolicy, Unit>
{
    public async ValueTask<Unit> Handle(OperatorClearNetworkPolicy request, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var access = await TenantAccessLock.AcquireAsync(db, request.TenantId, ct)
            ?? throw new OperationFailure(FailureCode.NotFound, "The tenant does not exist.");
        await NetworkPolicyMutation.SetAsync(db, access, null, request.ExpectedRevision, audit,
            AuditSource.Operator(await audit.SystemActorAsync(db, ct), "network-policy clear"), ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return default;
    }
}
