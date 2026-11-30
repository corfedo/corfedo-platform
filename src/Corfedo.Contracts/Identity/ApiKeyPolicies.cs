using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Identity;

/// <summary>The current user's effective personal-key policy; no target actor can be supplied.</summary>
[Operation("identity.api_key_policy.get_personal", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record GetPersonalApiKeyPolicyRequest : IOperation<GetPersonalApiKeyPolicyResponse>;

[MessagePackObject]
public sealed record GetPersonalApiKeyPolicyResponse
{
    [Key(0)] public required PersonalApiKeyPolicyView Policy { get; init; }
}

[MessagePackObject]
public sealed record PersonalApiKeyPolicyView
{
    [Key(0)] public required bool Enabled { get; init; }
    [Key(1)] public required TimeSpan DefaultLifetime { get; init; }
    [Key(2)] public required TimeSpan MaximumLifetime { get; init; }
}

public enum TenantApiKeySetting { Inherit, Enabled, Disabled }
public enum PersonalApiKeyOverride { Inherit, Allowed, Denied }

[Operation("identity.api_key_policy.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.ClientApplicationsRead)]
[MessagePackObject]
public sealed record GetApiKeyPolicyRequest : IOperation<GetApiKeyPolicyResponse>;

[MessagePackObject]
public sealed record GetApiKeyPolicyResponse
{
    [Key(0)] public required ApiKeyPolicyView Policy { get; init; }
}

[Operation("identity.api_key_policy.set_tenant", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.ClientApplicationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetTenantApiKeyPolicyRequest : IOperation<SetTenantApiKeyPolicyResponse>
{
    [Key(0)] public required TenantApiKeySetting PersonalApiKeys { get; init; }
    [Key(1)] public int? PersonalMaxLifetimeDays { get; init; }
    [Key(2)] public int? ServiceMaxLifetimeDays { get; init; }
    [Key(3)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        if (!Enum.IsDefined(PersonalApiKeys) || PersonalMaxLifetimeDays is < 1 or > 3650
            || ServiceMaxLifetimeDays is < 1 or > 3650 || ExpectedRevision < 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A supported policy, lifetimes of 1–3650 days and a non-negative revision are required.");
    }
}

[MessagePackObject]
public sealed record SetTenantApiKeyPolicyResponse
{
    [Key(0)] public required ApiKeyPolicyView Policy { get; init; }
}

[Operation("identity.api_key_policy.set_member", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.ClientApplicationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetMemberApiKeyPolicyRequest : IOperation<SetMemberApiKeyPolicyResponse>
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required PersonalApiKeyOverride PersonalApiKeys { get; init; }
    [Key(2)] public required long ExpectedAccessRevision { get; init; }
    public void Validate()
    {
        if (ActorId == Guid.Empty || !Enum.IsDefined(PersonalApiKeys) || ExpectedAccessRevision < 1)
            throw new OperationFailure(FailureCode.InvalidArgument, "A user actor, supported override and positive access revision are required.");
    }
}

[MessagePackObject]
public sealed record ApiKeyPolicyView
{
    [Key(0)] public required TenantApiKeySetting PersonalApiKeys { get; init; }
    [Key(1)] public double? PersonalMaxLifetimeDays { get; init; }
    [Key(2)] public double? ServiceMaxLifetimeDays { get; init; }
    [Key(3)] public required bool PersonalKeysEnabled { get; init; }
    [Key(4)] public required TimeSpan PersonalDefaultLifetime { get; init; }
    [Key(5)] public required TimeSpan PersonalMaximumLifetime { get; init; }
    [Key(6)] public TimeSpan? ServiceMaximumLifetime { get; init; }
    [Key(7)] public required PersonalApiKeyPolicyView InstallationDefaults { get; init; }
    [Key(8)] public required long Revision { get; init; }
}

[MessagePackObject]
public sealed record SetMemberApiKeyPolicyResponse
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required PersonalApiKeyOverride PersonalApiKeys { get; init; }
    [Key(2)] public required long AccessRevision { get; init; }
}
