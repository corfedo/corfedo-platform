using Corfedo.Contracts.Configuration;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;

namespace Corfedo.Identity.ApiKeys;

public sealed record ApiKeyLimits : ISettings
{
    public static string Section => "Identity:ApiKeys";

    public bool PersonalKeysEnabledByDefault { get; init; } = true;
    public TimeSpan PersonalDefaultLifetime { get; init; } = TimeSpan.FromDays(90);
    public TimeSpan PersonalMaximumLifetime { get; init; } = TimeSpan.FromDays(365);
    public int MaximumActiveKeysPerActor { get; init; } = 50;

    public void Validate()
    {
        if (PersonalDefaultLifetime <= TimeSpan.Zero || PersonalDefaultLifetime > PersonalMaximumLifetime
            || PersonalMaximumLifetime > TimeSpan.FromDays(3650) || MaximumActiveKeysPerActor < 1)
            throw new InvalidOperationException("API-key limits must be positive and within their supported bounds.");
    }
}

/// <summary>Resolves personal-key permission and current key lifetimes from installation, tenant and member policy.</summary>
public static class ApiKeyPolicy
{
    public static (bool PersonalKeysEnabled, TimeSpan PersonalDefaultLifetime, TimeSpan PersonalMaximumLifetime,
        TimeSpan? ServiceMaximumLifetime) Effective(ApiKeyLimits installation, TenantClientPolicy? tenantPolicy, TenantMembership? membership)
    {
        installation.Validate();
        if (tenantPolicy is not null && (!Enum.IsDefined(tenantPolicy.PersonalApiKeys)
            || tenantPolicy.PersonalApiKeyMaxLifetimeSeconds is <= 0 or > 315360000
            || tenantPolicy.ServiceApiKeyMaxLifetimeSeconds is <= 0 or > 315360000)
            || membership is not null && !Enum.IsDefined(membership.PersonalApiKeys))
            throw new InvalidOperationException("API-key policy is outside its supported values.");
        var tenantEnabled = tenantPolicy?.PersonalApiKeys switch
        {
            ApiKeyPolicySetting.Enabled => true,
            ApiKeyPolicySetting.Disabled => false,
            _ => installation.PersonalKeysEnabledByDefault
        };
        var enabled = membership?.PersonalApiKeys switch
        {
            MemberApiKeyPolicy.Allowed => true,
            MemberApiKeyPolicy.Denied => false,
            _ => tenantEnabled
        };
        var maximum = tenantPolicy?.PersonalApiKeyMaxLifetimeSeconds is { } personal
            ? TimeSpan.FromSeconds(personal) : installation.PersonalMaximumLifetime;
        var lifetime = installation.PersonalDefaultLifetime < maximum ? installation.PersonalDefaultLifetime : maximum;
        TimeSpan? serviceMaximum = tenantPolicy?.ServiceApiKeyMaxLifetimeSeconds is { } service ? TimeSpan.FromSeconds(service) : null;
        return (enabled, lifetime, maximum, serviceMaximum);
    }
}
