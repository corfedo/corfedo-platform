using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Integrations;

/// <summary>The settings only a Teams installation has.</summary>
[MessagePackObject]
public sealed record TeamsInstallationSettings
{
    /// <summary>
    /// Whether each top-level message of a personal chat is its own conversation, answered in the thread under it. Otherwise a personal chat is
    /// one conversation, answered at its top level.
    /// </summary>
    [Key(0)] public required bool PersonalChatThreads { get; init; }
}

/// <summary>The Teams settings of one of the tenant's Teams installations.</summary>
[Operation("integrations.teams_installations.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsRead)]
[MessagePackObject]
public sealed record GetTeamsInstallationRequest : IOperation<GetTeamsInstallationResponse>
{
    [Key(0)] public required Guid InstallationId { get; init; }

    public void Validate()
    {
        if (InstallationId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "An installation is required.");
    }
}

[MessagePackObject]
public sealed record GetTeamsInstallationResponse
{
    [Key(0)] public required TeamsInstallationSettings Settings { get; init; }
}

/// <summary>
/// Changes a Teams installation's settings at the installation's expected revision. A change applies to messages processed afterwards.
/// </summary>
[Operation("integrations.teams_installations.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ChangeTeamsInstallationRequest : IOperation<ChangeTeamsInstallationResponse>
{
    [Key(0)] public required Guid InstallationId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public required bool PersonalChatThreads { get; init; }

    public void Validate() => InstallationRules.Revision(InstallationId, ExpectedRevision);
}

/// <summary>The installation at its new revision, and its Teams settings.</summary>
[MessagePackObject]
public sealed record ChangeTeamsInstallationResponse
{
    [Key(0)] public required IntegrationInstallationDetail Installation { get; init; }
    [Key(1)] public required TeamsInstallationSettings Settings { get; init; }
}
