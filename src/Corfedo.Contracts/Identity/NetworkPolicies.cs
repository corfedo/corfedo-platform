using System.Net;
using System.Net.Sockets;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Identity;

/// <summary>
/// Network allowlist entries: an IPv4 or IPv6 address, or a network in CIDR notation without host bits. A bare address is a single-address
/// network. Entries are stored and returned in canonical form (<c>10.0.0.0/8</c>, <c>2001:db8::/32</c>). IPv4 addresses match IPv4-mapped IPv6
/// requests, so IPv6 entries may not overlap <c>::ffff:0:0/96</c>; a <c>/0</c> entry would allow every address and is rejected. Overlap is
/// computed on the raw 128-bit ranges: <see cref="IPNetwork.Contains"/> treats IPv4-mapped addresses specially.
/// </summary>
public static class NetworkAllowlists
{
    public const int MaximumWorkspaceEntries = 256;
    public const int MaximumKeyEntries = 32;
    public const int MaximumEntryLength = 64;


    /// <summary>The canonical networks of <paramref name="entries"/>; throws <see cref="FailureCode.InvalidArgument"/> for an invalid list.</summary>
    public static IPNetwork[] Parse(IReadOnlyList<string> entries, int maximum)
    {
        if (entries is null || entries.Count == 0 || entries.Count > maximum)
            throw new OperationFailure(FailureCode.InvalidArgument, $"Allowed networks need 1–{maximum} entries.");
        var networks = new IPNetwork[entries.Count];
        for (var i = 0; i < entries.Count; i++)
            networks[i] = TryParse(entries[i], out var network) ? network
                : throw new OperationFailure(FailureCode.InvalidArgument,
                    $"\"{Shorten(entries[i])}\" is not an IP address or a network such as 10.0.0.0/8 without host bits.");
        if (networks.Distinct().Count() != networks.Length)
            throw new OperationFailure(FailureCode.InvalidArgument, "Allowed networks must be distinct.");
        return networks;
    }

    /// <summary>The canonical text of each network.</summary>
    public static string[] Format(IEnumerable<IPNetwork> networks) => networks.Select(x => x.ToString()).ToArray();

    private static bool TryParse(string? entry, out IPNetwork network)
    {
        network = default;
        if (entry is null || entry.Length is 0 or > MaximumEntryLength) return false;
        var slash = entry.IndexOf('/');
        var text = slash < 0 ? entry : entry[..slash];
        // IPAddress also parses shorthand IPv4 forms such as "10" or "10.1"; only the dotted-quad form is accepted.
        if (!IPAddress.TryParse(text, out var address)
            || (address.AddressFamily == AddressFamily.InterNetwork ? address.ToString() != text : address.ScopeId != 0))
            return false;
        var bits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (slash < 0) network = new(address, bits);
        // IPNetwork clears host bits when parsing; an entry with host bits is rejected instead.
        else if (!int.TryParse(entry.AsSpan(slash + 1), System.Globalization.NumberStyles.None, null, out var prefix) || prefix is < 1
            || prefix > bits || !IPNetwork.TryParse(entry, out network) || !network.BaseAddress.Equals(address))
            return false;
        if (address.AddressFamily == AddressFamily.InterNetwork) return true;
        Span<byte> bytes = stackalloc byte[16];
        network.BaseAddress.TryWriteBytes(bytes, out _);
        var first = System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(bytes);
        var last = first + (network.PrefixLength == 0 ? UInt128.MaxValue : (UInt128.One << (128 - network.PrefixLength)) - 1);
        UInt128 mappedFirst = (UInt128)0xffff << 32, mappedLast = mappedFirst + uint.MaxValue;
        return last < mappedFirst || first > mappedLast;
    }

    private static string Shorten(string? value) => value is null ? "" : value.Length <= MaximumEntryLength ? value : value[..MaximumEntryLength] + "…";
}

/// <summary>
/// The workspace's network allowlist, and the caller's address as Corfedo sees it: the connection address, or the address a trusted proxy
/// forwarded.
/// </summary>
[Operation("identity.network_policy.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInRead | TenantPermissions.ClientApplicationsRead)]
[MessagePackObject]
public sealed record GetNetworkPolicyRequest : IOperation<GetNetworkPolicyResponse>;

[MessagePackObject]
public sealed record GetNetworkPolicyResponse
{
    [Key(0)] public required NetworkPolicyView Policy { get; init; }
    [Key(1)] public string? CurrentAddress { get; init; }
}

/// <summary>
/// Replaces the workspace's network allowlist, or turns it off with null. Every authenticated use of the workspace (browser, API, MCP and
/// token requests) must then come from a listed network; existing sessions and connections follow once the change feed delivers the change.
/// A list that excludes the caller's own address is refused.
/// </summary>
[Operation("identity.network_policy.set", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SignInWrite | TenantPermissions.ClientApplicationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetNetworkPolicyRequest : IOperation<SetNetworkPolicyResponse>
{
    /// <summary>The allowed networks; null removes the allowlist.</summary>
    [Key(0)] public IReadOnlyList<string>? Networks { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }

    public void Validate()
    {
        if (ExpectedRevision < 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A non-negative revision is required.");
        if (Networks is not null)
            NetworkAllowlists.Parse(Networks, NetworkAllowlists.MaximumWorkspaceEntries);
    }
}

[MessagePackObject]
public sealed record SetNetworkPolicyResponse
{
    [Key(0)] public required NetworkPolicyView Policy { get; init; }
}

[MessagePackObject]
public sealed record NetworkPolicyView
{
    /// <summary>The allowed networks in canonical form; null when the workspace has no allowlist.</summary>
    [Key(0)] public IReadOnlyList<string>? Networks { get; init; }
    /// <summary>The policy revision; 0 before the first change.</summary>
    [Key(1)] public required long Revision { get; init; }
}
