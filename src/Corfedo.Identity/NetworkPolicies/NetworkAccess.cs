using System.Diagnostics.Metrics;
using System.Net;
using Corfedo.Contracts.Execution;
using Microsoft.Extensions.Logging;

namespace Corfedo.Identity.NetworkPolicies;

/// <summary>
/// The one network rule every enforcement point applies: a request is allowed when the workspace has no allowlist or lists its address, and
/// the credential has no allowlist or lists its address. With an allowlist, a request without an address is refused.
/// </summary>
public static class NetworkAccess
{
    public const string WorkspaceDenied = "This network is not allowed for this workspace.";
    public const string KeyDenied = "This network is not allowed for this API key.";

    /// <summary>Null when allowed; otherwise the reason.</summary>
    public static string? Denial(TenantNetworkAccess workspace, NetworkAllowList? key, IPAddress? address) =>
        workspace.Workspace is { } list && !list.Admits(address) ? WorkspaceDenied
        : key is not null && !key.Admits(address) ? KeyDenied
        : null;
}

/// <summary>
/// Applies <see cref="NetworkAccess"/> at an enforcement point and records refusals: an Information log with the workspace, credential and
/// address, and the <c>corfedo.admission.network_denied</c> counter tagged by surface. Refusals are not audited, so addresses outside an
/// allowlist cannot drive database writes.
/// </summary>
public sealed partial class NetworkAccessDenials(ILogger<NetworkAccessDenials> logger)
{
    public const string MeterName = "Corfedo.NetworkAccess";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Denied = Meter.CreateCounter<long>("corfedo.admission.network_denied",
        description: "Requests refused by a workspace or API key network allowlist, by surface");

    /// <summary>Null when allowed; otherwise records the refusal and returns its reason.</summary>
    public string? Check(TenantNetworkAccess workspace, NetworkAllowList? key, IPAddress? address, string surface, Guid tenant, Guid credential)
    {
        var reason = NetworkAccess.Denial(workspace, key, address);
        if (reason is null) return null;
        Denied.Add(1, new KeyValuePair<string, object?>("surface", surface));
        Log.Denied(logger, surface, tenant, credential, address?.ToString() ?? "unknown", reason);
        return reason;
    }

    /// <summary>Throws <see cref="FailureCode.NetworkNotAllowed"/> unless the request is allowed.</summary>
    public void Require(TenantNetworkAccess workspace, NetworkAllowList? key, IPAddress? address, string surface, Guid tenant, Guid credential)
    {
        if (Check(workspace, key, address, surface, tenant, credential) is { } reason) throw new OperationFailure(FailureCode.NetworkNotAllowed, reason);
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Network allowlist refused a {Surface} request of tenant {TenantId} with credential {CredentialId} from {Address}: {Reason}")]
        internal static partial void Denied(ILogger logger, string surface, Guid tenantId, Guid credentialId, string address, string reason);
    }
}
