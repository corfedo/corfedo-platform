using System.Net;
using System.Net.Sockets;

namespace Corfedo.Runtime.Security;

/// <summary>
/// Classifies resolved addresses for outbound calls to hosts that tenants or third parties name (AI provider endpoints, client metadata
/// documents). Callers check every resolved address and connect only to the checked ones.
/// </summary>
public static class PublicAddresses
{
    /// <summary>
    /// Whether an address is publicly routable: not in any special-use block of the IANA registries (RFC 6890 and later) that is not
    /// globally reachable. IPv4: unspecified, private, shared, loopback, link-local (including cloud metadata), protocol assignments,
    /// documentation, 6to4 relay, benchmarking, multicast and reserved. IPv6: only global unicast (2000::/3) qualifies, without protocol
    /// assignments (including Teredo), documentation and the local-use NAT64 prefix. IPv4-mapped, IPv4-compatible and NAT64 addresses
    /// are judged by their embedded IPv4 address, 6to4 addresses by the IPv4 address after their prefix.
    /// </summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] is 0 or 10 or 127 or >= 224
                || (b[0] == 100 && b[1] is >= 64 and <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2)
                || (b[0] == 192 && b[1] == 88 && b[2] == 99)
                || (b[0] == 198 && b[1] is 18 or 19)
                || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                || (b[0] == 203 && b[1] == 0 && b[2] == 113));
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        var v6 = address.GetAddressBytes();
        // ::/96 (unspecified, loopback, IPv4-compatible) and NAT64 64:ff9b::/96 reach their embedded IPv4 address; 6to4 2002::/16 its
        // 32 bits after the prefix.
        if (v6.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0 || v6.AsSpan(0, 12).SequenceEqual(Nat64))
            return IsPublic(new IPAddress(v6[12..]));
        if (v6[0] == 0x20 && v6[1] == 0x02) return IsPublic(new IPAddress(v6[2..6]));
        // Global unicast 2000::/3 excludes unique-local, link-local, site-local, multicast, discard and the local-use NAT64 prefix.
        return (v6[0] & 0xe0) == 0x20
            // 2001::/23 protocol assignments (including Teredo), 2001:db8::/32 and 3fff::/20 documentation.
            && !(v6[0] == 0x20 && v6[1] == 0x01 && v6[2] <= 0x01)
            && !(v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x0d && v6[3] == 0xb8)
            && !(v6[0] == 0x3f && v6[1] == 0xff && v6[2] < 0x10);
    }

    private static readonly byte[] Nat64 = [0, 0x64, 0xff, 0x9b, 0, 0, 0, 0, 0, 0, 0, 0];
}
