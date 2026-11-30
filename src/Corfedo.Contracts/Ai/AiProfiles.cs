using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Ai;

public enum AiProfileAvailability { AllMembers = 0, Groups = 1 }

/// <summary>
/// The settings of one profile version: model, tools and budget ceilings. Tools are core tool names; budgets bound every run started with
/// the version, and a run request may lower them. Delegation is on when Tools has the delegate tool; subagent depth and fan-out are at least
/// 1, so they shape delegation and never turn it off.
/// </summary>
[MessagePackObject]
public sealed record AiProfileSettings
{
    public const int MaximumDescriptionLength = 1000, MaximumModelCallBudget = 500, MaximumToolCallsPerResponse = 64,
        MaximumScriptCallsPerRun = 100_000, MaximumOutputTokensPerCall = 128_000, MaximumRunDeadlineSeconds = 7200, MaximumDepth = 3, MaximumFanOut = 16;

    [Key(0)] public string Description { get; init; } = "";
    [Key(1)] public required Guid ProviderConnectionId { get; init; }
    [Key(2)] public required string Model { get; init; }
    [Key(3)] public string? SubagentModel { get; init; }
    [Key(4)] public string? Instructions { get; init; }
    [Key(5)] public required IReadOnlyList<string> Tools { get; init; }
    [Key(6)] public int ModelCallBudget { get; init; } = 40;
    [Key(7)] public int ToolCallsPerResponse { get; init; } = 16;
    [Key(8)] public int OutputTokensPerCall { get; init; } = 8192;
    [Key(9)] public int RunDeadlineSeconds { get; init; } = 900;
    [Key(10)] public int MaximumSubagentDepth { get; init; } = 2;
    [Key(11)] public int MaximumSubagentFanOut { get; init; } = 4;
    [Key(12)] public int ContextThresholdPercent { get; init; } = 50;
    [Key(13)] public decimal? CostCap { get; init; }
    // Tool calls of all scripts of a run together; scripts are offered when Tools has run_script.
    [Key(14)] public int ScriptCallsPerRun { get; init; } = 5000;

    public void Validate()
    {
        if (Description is null || Description.Length > MaximumDescriptionLength || Description.Any(c => char.IsControl(c) && c is not '\n')
            || ProviderConnectionId == Guid.Empty || Tools is null || Tools.Any(x => x is null) || Tools.Distinct(StringComparer.Ordinal).Count() != Tools.Count)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A profile has a description of at most {MaximumDescriptionLength} characters, a provider connection and distinct tools.");
        AiRules.Model(Model);
        if (SubagentModel is not null) AiRules.Model(SubagentModel);
        AiRules.Instructions(Instructions);
        if (ModelCallBudget is < 1 or > MaximumModelCallBudget || ToolCallsPerResponse is < 1 or > MaximumToolCallsPerResponse
            || ScriptCallsPerRun is < 1 or > MaximumScriptCallsPerRun
            || OutputTokensPerCall is < 1 or > MaximumOutputTokensPerCall || RunDeadlineSeconds is < 10 or > MaximumRunDeadlineSeconds
            || MaximumSubagentDepth is < 1 or > MaximumDepth || MaximumSubagentFanOut is < 1 or > MaximumFanOut || ContextThresholdPercent is < 10 or > 90)
            throw new OperationFailure(FailureCode.InvalidArgument, "A profile budget is outside its bounds.");
        AiRules.Amount(CostCap);
    }
}

/// <summary>A group whose members may use a profile, named so that AI administrators without group administration can read it.</summary>
[MessagePackObject]
public sealed record AiProfileGroup
{
    [Key(0)] public required Guid GroupId { get; init; }
    [Key(1)] public required string Name { get; init; }
}

[MessagePackObject]
public sealed record AiProfileView
{
    [Key(0)] public required Guid ProfileId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required AiProfileAvailability Availability { get; init; }
    /// <summary>The groups whose members may use the profile, in name order.</summary>
    [Key(3)] public required IReadOnlyList<AiProfileGroup> Groups { get; init; }
    [Key(4)] public required int Version { get; init; }
    [Key(5)] public required AiProfileSettings Settings { get; init; }
    [Key(6)] public required long Revision { get; init; }
    [Key(7)] public bool IsDefault { get; init; }
}

[Operation("ai.profiles.list", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record ListAiProfilesRequest : IOperation<ListAiProfilesResponse>;

[MessagePackObject]
public sealed record ListAiProfilesResponse
{
    [Key(0)] public required IReadOnlyList<AiProfileView> Profiles { get; init; }
}

/// <summary>
/// A profile the caller may use: its current version's description, model and tools, whether it is the tenant's default, and whether runs can
/// start with it (its provider connection is enabled).
/// </summary>
[MessagePackObject]
public sealed record AiAvailableProfile
{
    [Key(0)] public required Guid ProfileId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required int Version { get; init; }
    [Key(3)] public required string Description { get; init; }
    [Key(4)] public required string Model { get; init; }
    [Key(5)] public required IReadOnlyList<string> Tools { get; init; }
    [Key(6)] public bool IsDefault { get; init; }
    [Key(7)] public bool Usable { get; init; } = true;
}

[Operation("ai.profiles.available", PlatformRole.AiApi)]
[Expose(PlatformRole.Web, PlatformRole.Api)]
[RequiresTenant(TenantPermissions.AiInvoke)]
[MessagePackObject]
public sealed record ListAvailableAiProfilesRequest : IOperation<ListAvailableAiProfilesResponse>;

[MessagePackObject]
public sealed record ListAvailableAiProfilesResponse
{
    [Key(0)] public required IReadOnlyList<AiAvailableProfile> Profiles { get; init; }
}

[Operation("ai.profiles.create", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record CreateAiProfileRequest : IOperation<CreateAiProfileResponse>
{
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public required AiProfileAvailability Availability { get; init; }
    [Key(2)] public IReadOnlyList<Guid> GroupIds { get; init; } = [];
    [Key(3)] public required AiProfileSettings Settings { get; init; }

    public void Validate()
    {
        AiRules.Name(Name);
        AiProfileRules.Availability(Availability, GroupIds);
        if (Settings is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "Profile settings are required.");
        Settings.Validate();
    }
}

[MessagePackObject]
public sealed record CreateAiProfileResponse
{
    [Key(0)] public required AiProfileView Profile { get; init; }
}

/// <summary>
/// Saves a profile as one change: a changed name or changed settings publish the next version, which later runs start with (runs already
/// started keep theirs), and a changed availability applies at once. Unchanged parts are left as they are.
/// </summary>
[Operation("ai.profiles.update", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record UpdateAiProfileRequest : IOperation<UpdateAiProfileResponse>
{
    [Key(0)] public required Guid ProfileId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required AiProfileSettings Settings { get; init; }
    [Key(3)] public required AiProfileAvailability Availability { get; init; }
    [Key(4)] public IReadOnlyList<Guid> GroupIds { get; init; } = [];
    [Key(5)] public required long ExpectedRevision { get; init; }

    public void Validate()
    {
        AiRules.Name(Name);
        if (ProfileId == Guid.Empty || ExpectedRevision < 1 || Settings is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "A profile, its settings and its expected revision are required.");
        Settings.Validate();
        AiProfileRules.Availability(Availability, GroupIds);
    }
}

[MessagePackObject]
public sealed record UpdateAiProfileResponse
{
    [Key(0)] public required AiProfileView Profile { get; init; }
}

/// <summary>Deletes a profile; runs started with it keep their recorded version.</summary>
[Operation("ai.profiles.delete", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record DeleteAiProfileRequest : IOperation<DeleteAiProfileResponse>
{
    [Key(0)] public required Guid ProfileId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }

    public void Validate()
    {
        if (ProfileId == Guid.Empty || ExpectedRevision < 1)
            throw new OperationFailure(FailureCode.InvalidArgument, "A profile and its expected revision are required.");
    }
}

[MessagePackObject]
public sealed record DeleteAiProfileResponse
{
    [Key(0)] public required Guid ProfileId { get; init; }
}

/// <summary>Sets the profile new conversations start with; null removes the default.</summary>
[Operation("ai.profiles.default.set", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record SetAiDefaultProfileRequest : IOperation<SetAiDefaultProfileResponse>
{
    [Key(0)] public Guid? ProfileId { get; init; }
    /// <summary>The revision of the tenant's AI settings.</summary>
    [Key(1)] public required long ExpectedRevision { get; init; }

    public void Validate()
    {
        if (ProfileId == Guid.Empty || ExpectedRevision < 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "An optional profile and a non-negative expected revision are required.");
    }
}

[MessagePackObject]
public sealed record SetAiDefaultProfileResponse
{
    [Key(0)] public required long Revision { get; init; }
}

public static class AiProfileRules
{
    public const int MaximumGroups = 100;

    public static void Availability(AiProfileAvailability availability, IReadOnlyList<Guid>? groups)
    {
        if (!Enum.IsDefined(availability) || groups is null || groups.Count > MaximumGroups || groups.Any(x => x == Guid.Empty)
            || groups.Distinct().Count() != groups.Count || (availability == AiProfileAvailability.AllMembers) != (groups.Count == 0))
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"Availability is all members without groups, or 1–{MaximumGroups} distinct groups.");
    }
}
