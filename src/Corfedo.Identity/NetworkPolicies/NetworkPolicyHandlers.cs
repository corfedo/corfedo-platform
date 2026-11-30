using System.Net;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.NetworkPolicies;

public sealed class GetNetworkPolicyHandler(CorfedoDbContext db, AuditSource source) : IOperationHandler<GetNetworkPolicyRequest, GetNetworkPolicyResponse>
{
    public async ValueTask<GetNetworkPolicyResponse> Handle(GetNetworkPolicyRequest request, CancellationToken cancellationToken) => new()
    {
        Policy = NetworkPolicyMutation.View(await db.NetworkPolicies.AsNoTracking().SingleOrDefaultAsync(cancellationToken)),
        CurrentAddress = NetworkPolicyMutation.Address(source)?.ToString()
    };
}

/// <summary>
/// Replaces or removes the workspace's network allowlist. A list that excludes the caller's own address is refused, so an administrator
/// cannot lock themselves out from the browser; an operator command clears the list when every administrator is outside it.
/// </summary>
public sealed class SetNetworkPolicyHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, AuditLog audit,
    AuditSource source)
    : IOperationHandler<SetNetworkPolicyRequest, SetNetworkPolicyResponse>
{
    public async ValueTask<SetNetworkPolicyResponse> Handle(SetNetworkPolicyRequest request, CancellationToken cancellationToken)
    {
        var networks = request.Networks is null ? null : NetworkAllowlists.Parse(request.Networks, NetworkAllowlists.MaximumWorkspaceEntries);
        if (networks is not null && NetworkPolicyMutation.Address(source) is { } address && !new NetworkAllowList(networks).Admits(address))
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"The allowed networks must include your current address, {address}, or you would lose access to this workspace.");
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var access = await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (access is null) throw new OperationFailure(FailureCode.NotFound, "The tenant does not exist.");
        var policy = await NetworkPolicyMutation.SetAsync(db, access, networks, request.ExpectedRevision, audit, source, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Policy = NetworkPolicyMutation.View(policy) };
    }
}

/// <summary>Workspace network allowlist changes; they share the caller's context and transaction and never commit it.</summary>
public static class NetworkPolicyMutation
{
    /// <summary>
    /// Replaces the allowlist, or deletes it for null, under the caller's exclusive tenant access lock. Records the tenant access change with
    /// the unchanged access revision, which every admission snapshot of the workspace follows, and audits the previous and new lists.
    /// </summary>
    public static async Task<TenantNetworkPolicy?> SetAsync(CorfedoDbContext db, TenantAccessState access, IPNetwork[]? networks, long expectedRevision,
        AuditLog audit, AuditSource source, CancellationToken cancellationToken)
    {
        var policy = await db.InScope(db.NetworkPolicies)
            .SingleOrDefaultAsync(x => x.TenantId == access.TenantId, cancellationToken);
        if ((policy?.Revision ?? 0) != expectedRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "The network allowlist changed. Reload before editing.");
        var previous = policy is null ? null : NetworkAllowlists.Format(policy.AllowedNetworks);
        if (networks is null)
        {
            if (policy is null) return null;
            db.NetworkPolicies.Remove(policy);
            policy = null;
        }
        else if (policy is null) db.NetworkPolicies.Add(policy = new() { TenantId = access.TenantId, AllowedNetworks = networks });
        else
        {
            policy.AllowedNetworks = networks;
            policy.Revision = checked(policy.Revision + 1);
        }
        var current = policy is null ? null : NetworkAllowlists.Format(policy.AllowedNetworks);
        ChangeFeed.Record(db, ChangeKind.TenantAccess, access.TenantId, null, access.Revision);
        audit.Append(db, source.ForTenant(access.TenantId),
            AuditActions.NetworkPolicyChanged.For(AuditRef.Tenant(access.TenantId), new() { From = previous, To = current }));
        return policy;
    }

    public static NetworkPolicyView View(TenantNetworkPolicy? policy) => new()
    {
        Networks = policy is null ? null : NetworkAllowlists.Format(policy.AllowedNetworks), Revision = policy?.Revision ?? 0
    };

    /// <summary>
    /// The address of the invocation's request, when it came through a public request. An IPv4 client of a dual-stack listener is shown as
    /// its IPv4 address; the allowlists match both forms.
    /// </summary>
    public static IPAddress? Address(AuditSource source) =>
        source.NetworkAddress is { } text && IPAddress.TryParse(text, out var address) ? address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address : null;
}
