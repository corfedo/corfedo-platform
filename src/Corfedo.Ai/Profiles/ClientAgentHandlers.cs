using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Audit;
using Corfedo.Ai.Spending;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Profiles;

public sealed class GetAiClientAgentsHandler(CorfedoDbContext db) : IOperationHandler<GetAiClientAgentsRequest, GetAiClientAgentsResponse>
{
    public async ValueTask<GetAiClientAgentsResponse> Handle(GetAiClientAgentsRequest request, CancellationToken cancellationToken)
    {
        var settings = await db.AiTenantSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken) ?? new();
        return new()
        {
            Api = new() { Enabled = settings.ApiAgentEnabled, ProfileId = settings.ApiAgentProfileId },
            Mcp = new() { Enabled = settings.McpAgentEnabled, ProfileId = settings.McpAgentProfileId }, Revision = settings.Revision
        };
    }
}

public sealed class GetAiClientAgentStatusHandler(CorfedoDbContext db) : IOperationHandler<GetAiClientAgentStatusRequest, GetAiClientAgentStatusResponse>
{
    public async ValueTask<GetAiClientAgentStatusResponse> Handle(GetAiClientAgentStatusRequest request, CancellationToken cancellationToken)
    {
        var settings = await db.AiTenantSettings.AsNoTracking().Select(x => new { x.ApiAgentEnabled, x.McpAgentEnabled }).SingleOrDefaultAsync(cancellationToken);
        return new() { Api = settings?.ApiAgentEnabled ?? false, Mcp = settings?.McpAgentEnabled ?? false };
    }
}

public sealed class SetAiClientAgentsHandler(CorfedoDbContext db, ICurrentActor invocation, AuditLog audit, AuditSource source)
    : IOperationHandler<SetAiClientAgentsRequest, SetAiClientAgentsResponse>
{
    public async ValueTask<SetAiClientAgentsResponse> Handle(SetAiClientAgentsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AiConfigurationLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        var settings = await TenantAiSettings.LockAsync(db, invocation.TenantId, request.ExpectedRevision, cancellationToken);
        var ids = new[] { request.Api.ProfileId, request.Mcp.ProfileId }.OfType<Guid>().Distinct().ToArray();
        var profiles = await db.AgentProfiles.AsNoTracking().Where(x => ids.Contains(x.ProfileId) && !x.IsDeleted).ToDictionaryAsync(x => x.ProfileId, cancellationToken);
        if (profiles.Count != ids.Length) throw new OperationFailure(FailureCode.NotFound, "The profile does not exist.");
        var api = Change(ClientAgents.Api, settings.ApiAgentEnabled, settings.ApiAgentProfileId, request.Api, profiles);
        var mcp = Change(ClientAgents.Mcp, settings.McpAgentEnabled, settings.McpAgentProfileId, request.Mcp, profiles);
        if (api || mcp)
        {
            (settings.ApiAgentEnabled, settings.ApiAgentProfileId) = (request.Api.Enabled, request.Api.ProfileId);
            (settings.McpAgentEnabled, settings.McpAgentProfileId) = (request.Mcp.Enabled, request.Mcp.ProfileId);
            settings.Revision++;
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { Revision = settings.Revision };
    }

    private bool Change(string channel, bool enabled, Guid? profileId, AiClientAgent requested, IReadOnlyDictionary<Guid, AgentProfile> profiles)
    {
        if (enabled == requested.Enabled && profileId == requested.ProfileId) return false;
        var entry = AuditActions.AiClientAgentChanged.For(AuditRef.Tenant(invocation.TenantId), new() { Channel = channel, Enabled = requested.Enabled });
        audit.Append(db, source, requested.ProfileId is { } id ? entry.With(AuditReferenceRole.Profile, ProfileViews.Subject(profiles[id])) : entry);
        return true;
    }
}

/// <summary>
/// Corfedo AI per client channel. Runs from the public API and MCP need their channel turned on and use the channel's profile; the
/// browser and integrations have no switch.
/// </summary>
internal static class ClientAgents
{
    public const string Api = "api", Mcp = "mcp";

    public static bool Governs(AgentRunOrigin origin) => origin is AgentRunOrigin.Api or AgentRunOrigin.Mcp;

    /// <summary>The profile of a channel with a switch while its agent is on; null when it is off or the channel has no switch.</summary>
    public static async Task<Guid?> ProfileAsync(CorfedoDbContext db, AgentRunOrigin origin, CancellationToken cancellationToken) => origin switch
    {
        AgentRunOrigin.Api => await db.AiTenantSettings.AsNoTracking().Where(x => x.ApiAgentEnabled).Select(x => x.ApiAgentProfileId).SingleOrDefaultAsync(cancellationToken),
        AgentRunOrigin.Mcp => await db.AiTenantSettings.AsNoTracking().Where(x => x.McpAgentEnabled).Select(x => x.McpAgentProfileId).SingleOrDefaultAsync(cancellationToken),
        _ => null
    };

    /// <summary>The profile runs from <paramref name="origin"/> use, or null for a channel without a switch; a channel that is off is denied.</summary>
    public static async Task<Guid?> RequiredProfileAsync(CorfedoDbContext db, AgentRunOrigin origin, CancellationToken cancellationToken)
    {
        if (!Governs(origin)) return null;
        return await ProfileAsync(db, origin, cancellationToken) ?? throw new OperationFailure(FailureCode.PermissionDenied,
            $"Corfedo AI is turned off for {(origin == AgentRunOrigin.Api ? "the API" : "MCP")}.");
    }
}
