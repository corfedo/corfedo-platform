using Corfedo.Contracts.Identity;
using Corfedo.Data.Entities.OAuth;

namespace Corfedo.Identity.ApiKeys;

internal static class ApiKeyPolicyViews
{
    internal static ApiKeyPolicyView View(ApiKeyLimits installation, TenantClientPolicy? policy)
    {
        var effective = ApiKeyPolicy.Effective(installation, policy, null);
        return new()
        {
            PersonalApiKeys = policy is null ? TenantApiKeySetting.Inherit : (TenantApiKeySetting)policy.PersonalApiKeys,
            PersonalMaxLifetimeDays = policy?.PersonalApiKeyMaxLifetimeSeconds / 86400d,
            ServiceMaxLifetimeDays = policy?.ServiceApiKeyMaxLifetimeSeconds / 86400d,
            PersonalKeysEnabled = effective.PersonalKeysEnabled,
            PersonalDefaultLifetime = effective.PersonalDefaultLifetime, PersonalMaximumLifetime = effective.PersonalMaximumLifetime,
            ServiceMaximumLifetime = effective.ServiceMaximumLifetime,
            InstallationDefaults = new() { Enabled = installation.PersonalKeysEnabledByDefault,
                DefaultLifetime = installation.PersonalDefaultLifetime, MaximumLifetime = installation.PersonalMaximumLifetime },
            Revision = policy?.Revision ?? 0
        };
    }
}
