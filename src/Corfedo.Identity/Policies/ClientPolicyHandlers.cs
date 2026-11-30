using System.Data;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Entities.System;
using Corfedo.Identity.OAuth.Validation;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Policies;

public sealed class GetClientPolicyHandler(CorfedoDbContext db, ICurrentActor caller) : IOperationHandler<GetClientPolicyRequest, GetClientPolicyResponse>
{
    public async ValueTask<GetClientPolicyResponse> Handle(GetClientPolicyRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var policy = await db.ClientPolicies.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        var view = await ClientPolicyViews.ViewAsync(db, policy, cancellationToken);
        var groups = await db.GroupMembers.AsNoTracking().Where(x => x.ActorId == caller.ActorId).Select(x => x.GroupId).ToArrayAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Policy = view, CallerGroups = groups };
    }
}

/// <summary>
/// The workspace's admitted channels and MCP clients for the calling member. Custom client IDs and groups stay with administrators;
/// members learn only whether each channel is open to them and that some custom clients are selected.
/// </summary>
public sealed class GetClientAccessHandler(CorfedoDbContext db, ICurrentActor caller) : IOperationHandler<GetClientAccessRequest, GetClientAccessResponse>
{
    public async ValueTask<GetClientAccessResponse> Handle(GetClientAccessRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var policy = await db.ClientPolicies.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        var api = await WorkspaceClientPolicy.OpensAsync(db, policy, caller.TenantId, caller.ActorId, ClientPolicyChannel.Api, cancellationToken);
        var mcp = await WorkspaceClientPolicy.OpensAsync(db, policy, caller.TenantId, caller.ActorId, ClientPolicyChannel.Mcp, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var selected = policy?.SelectedMcpClients ?? [];
        return new()
        {
            ApiEnabled = api, McpEnabled = mcp, McpClients = (McpClientSelection)(policy?.McpClients ?? McpClientMode.All),
            SelectedCatalogueClients = selected.Where(x => ClientCatalogue.Find(x) is not null).ToArray(),
            CustomClientsSelected = selected.Any(x => ClientCatalogue.Find(x) is null)
        };
    }
}

/// <summary>
/// Replaces the workspace client policy. Consent holds the policy row shared, so a decision in progress completes under the policy it
/// was checked against; issued connections are re-evaluated at exchange, refresh and, once the change feed delivers the change, admission.
/// </summary>
public sealed class SetClientPolicyHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, AuditLog audit,
    AuditSource source)
    : IOperationHandler<SetClientPolicyRequest, SetClientPolicyResponse>
{
    public async ValueTask<SetClientPolicyResponse> Handle(SetClientPolicyRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // The tenant lock also serializes creation when there is no policy row to lock.
        var access = await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (access is null) throw new OperationFailure(FailureCode.NotFound, "The tenant does not exist.");
        var policy = await db.ClientPolicies.SingleOrDefaultAsync(cancellationToken);
        if ((policy?.Revision ?? 0) != request.ExpectedRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "The client policy changed. Reload before editing.");
        var requested = request.ApiGroups.Concat(request.McpGroups).Distinct().ToArray();
        if (requested.Length != 0 && await db.Groups.CountAsync(x => requested.Contains(x.GroupId) && !x.IsDeleted, cancellationToken) != requested.Length)
            throw new OperationFailure(FailureCode.NotFound, "A group does not exist.");
        if (policy is null) db.ClientPolicies.Add(policy = new() { TenantId = caller.TenantId });
        else policy.Revision = checked(policy.Revision + 1);
        var stored = await db.ClientPolicyGroups.ToListAsync(cancellationToken);
        var detail = ChangeDetail(policy, stored, request);
        policy.ApiAccess = (ChannelAccessMode)request.ApiAccess;
        policy.McpAccess = (ChannelAccessMode)request.McpAccess;
        policy.McpClients = (McpClientMode)request.McpClients;
        policy.SelectedMcpClients = request.SelectedMcpClients.ToArray();
        var wanted = request.ApiGroups.Select(x => (Channel: ClientPolicyChannel.Api, GroupId: x))
            .Concat(request.McpGroups.Select(x => (Channel: ClientPolicyChannel.Mcp, GroupId: x))).ToHashSet();
        db.ClientPolicyGroups.RemoveRange(stored.Where(x => !wanted.Contains((x.Channel, x.GroupId))));
        db.ClientPolicyGroups.AddRange(wanted.Where(x => !stored.Any(row => row.Channel == x.Channel && row.GroupId == x.GroupId))
            .Select(x => new TenantClientPolicyGroup { TenantId = caller.TenantId, Channel = x.Channel, GroupId = x.GroupId }));
        // Connection admission caches the tenant policy; the access row announces the change with its unchanged revision.
        ChangeFeed.Record(db, ChangeKind.TenantAccess, caller.TenantId, null, access.Revision);
        audit.Append(db, source, AuditActions.ClientPolicyChanged.For(AuditRef.Tenant(caller.TenantId), detail));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Policy = await ClientPolicyViews.ViewAsync(db, policy, cancellationToken) };
    }

    /// <summary>The change from the stored policy, or from the defaults a new policy row starts with.</summary>
    private static ClientPolicyChangedDetail ChangeDetail(TenantClientPolicy policy, IReadOnlyList<TenantClientPolicyGroup> stored, SetClientPolicyRequest request)
    {
        var added = request.SelectedMcpClients.Except(policy.SelectedMcpClients, StringComparer.Ordinal).ToArray();
        var removed = policy.SelectedMcpClients.Except(request.SelectedMcpClients, StringComparer.Ordinal).ToArray();
        static bool Catalogue(string client) => ClientCatalogue.Find(client) is not null;
        var api = stored.Where(x => x.Channel == ClientPolicyChannel.Api).Select(x => x.GroupId).ToArray();
        var mcp = stored.Where(x => x.Channel == ClientPolicyChannel.Mcp).Select(x => x.GroupId).ToArray();
        return new()
        {
            Api = AuditChange.Of(AuditNames.Of(policy.ApiAccess), AuditNames.Of((ChannelAccessMode)request.ApiAccess)),
            Mcp = AuditChange.Of(AuditNames.Of(policy.McpAccess), AuditNames.Of((ChannelAccessMode)request.McpAccess)),
            ApiGroupsAdded = request.ApiGroups.Except(api).Count(), ApiGroupsRemoved = api.Except(request.ApiGroups).Count(),
            McpGroupsAdded = request.McpGroups.Except(mcp).Count(), McpGroupsRemoved = mcp.Except(request.McpGroups).Count(),
            McpClients = AuditChange.Of(AuditNames.Of(policy.McpClients), AuditNames.Of((McpClientMode)request.McpClients)),
            CatalogueClientsAdded = added.Where(Catalogue).ToArray(), CatalogueClientsRemoved = removed.Where(Catalogue).ToArray(),
            CustomClientsAdded = added.Count(x => !Catalogue(x)), CustomClientsRemoved = removed.Count(x => !Catalogue(x))
        };
    }
}

internal static class ClientPolicyViews
{
    /// <summary>The policy with the current groups of each channel; deleted groups are left out.</summary>
    internal static async Task<ClientPolicyView> ViewAsync(CorfedoDbContext db, TenantClientPolicy? policy, CancellationToken cancellationToken)
    {
        var groups = policy is null ? [] : await (from selected in db.ClientPolicyGroups.AsNoTracking()
                                                  join @group in db.Groups.AsNoTracking() on selected.GroupId equals @group.GroupId
                                                  where !@group.IsDeleted
                                                  orderby @group.Name, @group.GroupId
                                                  select new { selected.Channel, Group = new ClientAccessGroup { GroupId = @group.GroupId, Name = @group.Name } })
            .ToArrayAsync(cancellationToken);
        return new()
        {
            ApiAccess = (ChannelAccess)(policy?.ApiAccess ?? ChannelAccessMode.AllMembers),
            ApiGroups = groups.Where(x => x.Channel == ClientPolicyChannel.Api).Select(x => x.Group).ToArray(),
            McpAccess = (ChannelAccess)(policy?.McpAccess ?? ChannelAccessMode.AllMembers),
            McpGroups = groups.Where(x => x.Channel == ClientPolicyChannel.Mcp).Select(x => x.Group).ToArray(),
            McpClients = (McpClientSelection)(policy?.McpClients ?? McpClientMode.All), SelectedMcpClients = Array.AsReadOnly(policy?.SelectedMcpClients ?? []),
            Catalogue = ClientCatalogue.Entries.Select(x => new ClientCatalogueItem { Name = x.Name, DisplayName = x.DisplayName, ClientIds = x.ClientIds }).ToArray(),
            Revision = policy?.Revision ?? 0
        };
    }
}
