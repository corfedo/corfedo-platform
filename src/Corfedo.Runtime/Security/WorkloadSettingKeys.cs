using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;

namespace Corfedo.Runtime.Security;

/// <summary>The configuration keys of workload authentication.</summary>
public static class WorkloadSettingKeys
{
    public const string TrustDomain = "Workload:TrustDomain";
    public const string CertificateAuthorities = "Workload:CertificateAuthorities";
    public const string Certificate = "Workload:Certificate";
    public const string Key = "Workload:Key";
    public const string CallerAuthentication = "Workload:CallerAuthentication";
    public const string TransportProtectedExternally = "Workload:TransportProtectedExternally";

    /// <summary>The address of a remote <paramref name="owner"/>.</summary>
    public static string Address(PlatformRole owner) => $"Workload:Addresses:{PlatformRoles.Name(owner)}";
}
