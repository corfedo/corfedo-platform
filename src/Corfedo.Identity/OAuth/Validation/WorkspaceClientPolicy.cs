using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.OAuth;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.OAuth.Validation;

/// <summary>
/// Whether a workspace admits a client on a channel: each channel is open to every member, to members of its selected groups or to nobody,
/// and MCP admits every client or only the selected catalogue entries and custom client IDs. Checked before a metadata document is
/// resolved for a new authorization, at consent, and in every connection evaluation (code exchange, refresh and resource admission),
/// for interactive connections and API keys alike.
/// </summary>
public static class WorkspaceClientPolicy
{
    /// <summary>
    /// The resource must be exactly a workspace API or MCP resource (<see cref="WorkspaceResources.Channel"/>); issuance and admission bind
    /// it to the request host. Any other resource is denied.
    /// </summary>
    public static ClientConnectionDenial? Denial(TenantClientPolicy? policy, string clientId, string resource, bool? inSelectedGroup) =>
        Denial(policy, clientId, WorkspaceResources.Channel(resource), inSelectedGroup);

    /// <summary>
    /// Why the workspace does not admit the client on the channel of a resource already resolved, or null when it does; a null channel is
    /// denied. <paramref name="inSelectedGroup"/> is null before sign-in, when a channel open to selected groups is admitted pending the
    /// check at consent.
    /// </summary>
    public static ClientConnectionDenial? Denial(TenantClientPolicy? policy, string clientId, InvocationChannel? channel, bool? inSelectedGroup)
    {
        var mode = channel switch
        {
            InvocationChannel.Api => policy?.ApiAccess ?? ChannelAccessMode.AllMembers,
            InvocationChannel.Mcp => policy?.McpAccess ?? ChannelAccessMode.AllMembers,
            _ => ChannelAccessMode.Off
        };
        if (mode == ChannelAccessMode.Off) return ClientConnectionDenial.ClientNotAllowed;
        if (channel == InvocationChannel.Mcp && policy is { McpClients: McpClientMode.Selected }
            && !policy.SelectedMcpClients.Any(x => x == clientId || ClientCatalogue.Find(x)?.ClientIds.Contains(clientId, StringComparer.Ordinal) == true))
            return ClientConnectionDenial.ClientNotAllowed;
        return mode == ChannelAccessMode.Groups && inSelectedGroup == false ? ClientConnectionDenial.GroupNotAllowed : null;
    }

    /// <summary>Whether the policy opens the channel to the actor, regardless of the client.</summary>
    public static async Task<bool> OpensAsync(CorfedoDbContext db, TenantClientPolicy? policy, Guid tenantId, Guid actorId, ClientPolicyChannel channel,
        CancellationToken cancellationToken) => (channel == ClientPolicyChannel.Api ? policy?.ApiAccess : policy?.McpAccess) switch
    {
        null or ChannelAccessMode.AllMembers => true,
        ChannelAccessMode.Groups => await InGroupAsync(db, tenantId, actorId, channel, cancellationToken),
        _ => false
    };

    /// <summary>
    /// Whether the actor belongs to one of the groups the policy selects for the channel; false without a query when the channel is not
    /// open to selected groups.
    /// </summary>
    public static Task<bool> InSelectedGroupAsync(CorfedoDbContext db, TenantClientPolicy? policy, Guid tenantId, Guid actorId, InvocationChannel? channel,
        CancellationToken cancellationToken) => Channel(channel) is { } selected
        && (selected == ClientPolicyChannel.Api ? policy?.ApiAccess : policy?.McpAccess) == ChannelAccessMode.Groups
            ? InGroupAsync(db, tenantId, actorId, selected, cancellationToken) : Task.FromResult(false);

    private static Task<bool> InGroupAsync(CorfedoDbContext db, Guid tenantId, Guid actorId, ClientPolicyChannel selected, CancellationToken cancellationToken)
    {
        // Deleting a group deletes its members, so the soft-deletion filter, which reads identity.groups, adds nothing; the API and MCP
        // processes cannot read that table.
        var members = db.InScope(db.GroupMembers).IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion])
            .Where(x => x.TenantId == tenantId && x.ActorId == actorId);
        return db.InScope(db.ClientPolicyGroups).AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId && x.Channel == selected && members.Any(member => member.GroupId == x.GroupId), cancellationToken);
    }

    private static ClientPolicyChannel? Channel(InvocationChannel? channel) => channel switch
    {
        InvocationChannel.Api => ClientPolicyChannel.Api,
        InvocationChannel.Mcp => ClientPolicyChannel.Mcp,
        _ => null
    };
}
