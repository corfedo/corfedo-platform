using Corfedo.Runtime.Security;

namespace Corfedo.Host.Transport;

/// <summary>The transport settings of workload calls: <c>Workload:CallerAuthentication</c> and <c>Workload:TransportProtectedExternally</c>.</summary>
internal static class WorkloadSettings
{
    internal static WorkloadCallerAuthentication CallerAuthentication(IConfiguration configuration) =>
        configuration[WorkloadSettingKeys.CallerAuthentication] is not { Length: > 0 } value ? WorkloadCallerAuthentication.Certificate
            : Enum.TryParse<WorkloadCallerAuthentication>(value, ignoreCase: false, out var parsed) && Enum.IsDefined(parsed) ? parsed
            : throw new InvalidOperationException($"{WorkloadSettingKeys.CallerAuthentication} must be Certificate or Token.");

    internal static bool TransportProtectedExternally(IConfiguration configuration) =>
        configuration[WorkloadSettingKeys.TransportProtectedExternally] is not { Length: > 0 } value ? false
            : bool.TryParse(value, out var parsed) ? parsed
            : throw new InvalidOperationException($"{WorkloadSettingKeys.TransportProtectedExternally} must be true or false.");
}
