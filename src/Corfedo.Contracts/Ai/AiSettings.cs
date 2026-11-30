using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Ai;

[Operation("ai.settings.get", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record GetAiSettingsRequest : IOperation<GetAiSettingsResponse>;

/// <summary>The tenant's AI settings; revision 0 means the defaults (no limits, no instructions, no default profile).</summary>
[MessagePackObject]
public sealed record GetAiSettingsResponse
{
    [Key(0)] public decimal? TenantMonthlyLimit { get; init; }
    [Key(1)] public decimal? ActorMonthlyLimit { get; init; }
    [Key(2)] public string? Instructions { get; init; }
    [Key(3)] public required long Revision { get; init; }
    [Key(4)] public Guid? DefaultProfileId { get; init; }
}

/// <summary>Sets the tenant's monthly limit and the default monthly limit of each actor; null removes a limit.</summary>
[Operation("ai.limits.set", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record SetAiSpendingLimitsRequest : IOperation<SetAiSpendingLimitsResponse>
{
    [Key(0)] public decimal? TenantMonthlyLimit { get; init; }
    [Key(1)] public decimal? ActorMonthlyLimit { get; init; }
    [Key(2)] public required long ExpectedRevision { get; init; }

    public void Validate()
    {
        AiRules.Amount(TenantMonthlyLimit);
        AiRules.Amount(ActorMonthlyLimit);
        if (ExpectedRevision < 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A non-negative expected revision is required.");
    }
}

[MessagePackObject]
public sealed record SetAiSpendingLimitsResponse
{
    [Key(0)] public required long Revision { get; init; }
}

/// <summary>Sets the tenant instructions every new run's system prompt carries; null removes them.</summary>
[Operation("ai.instructions.set", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record SetAiInstructionsRequest : IOperation<SetAiInstructionsResponse>
{
    [Key(0)] public string? Instructions { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }

    public void Validate()
    {
        AiRules.Instructions(Instructions);
        if (ExpectedRevision < 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A non-negative expected revision is required.");
    }
}

[MessagePackObject]
public sealed record SetAiInstructionsResponse
{
    [Key(0)] public required long Revision { get; init; }
}

/// <summary>An actor's monthly limit override with the actor's name in the tenant directory (null when unnamed).</summary>
[MessagePackObject]
public sealed record AiActorLimit
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required decimal MonthlyLimit { get; init; }
    [Key(2)] public string? DisplayName { get; init; }
    [Key(3)] public bool ServiceAccount { get; init; }
}

[Operation("ai.limits.overrides.list", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record ListAiActorLimitsRequest : IOperation<ListAiActorLimitsResponse>
{
    [Key(0)] public string? Cursor { get; init; }
    [Key(1)] public int Limit { get; init; } = 50;

    public void Validate()
    {
        if (Limit is < 1 or > 200 || Cursor is { Length: 0 or > 4096 })
            throw new OperationFailure(FailureCode.InvalidArgument, "A page has a limit of 1–200 and an optional valid cursor.");
    }
}

[MessagePackObject]
public sealed record ListAiActorLimitsResponse
{
    [Key(0)] public required IReadOnlyList<AiActorLimit> Overrides { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
}

/// <summary>One actor's monthly limit override; null when the actor has none and the limit for each member applies.</summary>
[Operation("ai.limits.overrides.get", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record GetAiActorLimitRequest : IOperation<GetAiActorLimitResponse>
{
    [Key(0)] public required Guid ActorId { get; init; }

    public void Validate()
    {
        if (ActorId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "An actor is required.");
    }
}

[MessagePackObject]
public sealed record GetAiActorLimitResponse
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public decimal? MonthlyLimit { get; init; }
}

/// <summary>Sets an actor's monthly limit, raising or lowering the default; null removes the override.</summary>
[Operation("ai.limits.overrides.set", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record SetAiActorLimitRequest : IOperation<SetAiActorLimitResponse>
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public decimal? MonthlyLimit { get; init; }

    public void Validate()
    {
        if (ActorId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "An actor is required.");
        AiRules.Amount(MonthlyLimit);
    }
}

[MessagePackObject]
public sealed record SetAiActorLimitResponse
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public decimal? MonthlyLimit { get; init; }
}

/// <summary>Committed spend in the current UTC calendar month against a limit; spend resets at <see cref="ResetsAt"/>.</summary>
[MessagePackObject]
public sealed record AiSpend
{
    [Key(0)] public required DateTimeOffset MonthStart { get; init; }
    [Key(1)] public required DateTimeOffset ResetsAt { get; init; }
    [Key(2)] public required decimal Amount { get; init; }
    [Key(3)] public decimal? Limit { get; init; }
}

/// <summary>The caller's own spend and effective limit, and whether the tenant's limit is reached.</summary>
[Operation("ai.usage.actor", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiInvoke)]
[MessagePackObject]
public sealed record GetAiActorUsageRequest : IOperation<GetAiActorUsageResponse>;

[MessagePackObject]
public sealed record GetAiActorUsageResponse
{
    [Key(0)] public required AiSpend Actor { get; init; }
    [Key(1)] public required bool TenantLimitReached { get; init; }
}

/// <summary>The tenant's spend and limit in the current month.</summary>
[Operation("ai.usage.tenant", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record GetAiTenantUsageRequest : IOperation<GetAiTenantUsageResponse>;

[MessagePackObject]
public sealed record GetAiTenantUsageResponse
{
    [Key(0)] public required AiSpend Tenant { get; init; }
}

public enum AiLimitScope { Actor = 0, Tenant = 1 }

/// <summary>Whether Corfedo AI answers over one client channel, and the profile its runs use there; a channel that is on has a profile.</summary>
[MessagePackObject]
public sealed record AiClientAgent
{
    [Key(0)] public required bool Enabled { get; init; }
    [Key(1)] public Guid? ProfileId { get; init; }

    public void Validate(string channel)
    {
        if (ProfileId == Guid.Empty || (Enabled && ProfileId is null))
            throw new OperationFailure(FailureCode.InvalidArgument, $"Corfedo AI over {channel} needs a profile while it is on.");
    }
}

/// <summary>Corfedo AI over the public API (and the SDKs and CLI) and over MCP; both are off by default.</summary>
[Operation("ai.client_agents.get", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record GetAiClientAgentsRequest : IOperation<GetAiClientAgentsResponse>;

[MessagePackObject]
public sealed record GetAiClientAgentsResponse
{
    [Key(0)] public required AiClientAgent Api { get; init; }
    [Key(1)] public required AiClientAgent Mcp { get; init; }
    /// <summary>The revision of the tenant's AI settings.</summary>
    [Key(2)] public required long Revision { get; init; }
}

/// <summary>Turns Corfedo AI on or off per client channel and chooses the profile each channel's runs use.</summary>
[Operation("ai.client_agents.set", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record SetAiClientAgentsRequest : IOperation<SetAiClientAgentsResponse>
{
    [Key(0)] public required AiClientAgent Api { get; init; }
    [Key(1)] public required AiClientAgent Mcp { get; init; }
    [Key(2)] public required long ExpectedRevision { get; init; }

    public void Validate()
    {
        if (Api is null || Mcp is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "Both channels are required.");
        Api.Validate("the API");
        Mcp.Validate("MCP");
        if (ExpectedRevision < 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A non-negative expected revision is required.");
    }
}

[MessagePackObject]
public sealed record SetAiClientAgentsResponse
{
    [Key(0)] public required long Revision { get; init; }
}

/// <summary>Which client channels Corfedo AI answers on, readable by every member.</summary>
[Operation("ai.client_agents.status", PlatformRole.AiApi)]
[Expose(PlatformRole.Web, PlatformRole.Mcp)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record GetAiClientAgentStatusRequest : IOperation<GetAiClientAgentStatusResponse>;

[MessagePackObject]
public sealed record GetAiClientAgentStatusResponse
{
    [Key(0)] public required bool Api { get; init; }
    [Key(1)] public required bool Mcp { get; init; }
}
