using System.Net;

namespace Corfedo.Data.Entities.Identity;

/// <summary>
/// A workspace's network allowlist. Authenticated use of the workspace must come from one of the networks; a workspace without a row has
/// no allowlist, and turning the allowlist off deletes the row.
/// </summary>
public sealed class TenantNetworkPolicy
{
    public Guid TenantId { get; set; }
    public IPNetwork[] AllowedNetworks { get; set; } = [];
    public long Revision { get; set; } = 1;
}
