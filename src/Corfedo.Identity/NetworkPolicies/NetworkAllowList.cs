using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Corfedo.Identity.NetworkPolicies;

/// <summary>
/// An allowlist of networks as sorted, merged address ranges, built once when its snapshot entry loads. IPv4 networks and addresses are
/// compared in the IPv4-mapped IPv6 space, so an IPv4-mapped request address matches its IPv4 network. A check is a binary search that
/// allocates nothing.
/// </summary>
public sealed class NetworkAllowList
{
    private readonly UInt128[] _starts;
    private readonly UInt128[] _ends;

    public NetworkAllowList(IEnumerable<IPNetwork> networks)
    {
        var ranges = networks.Select(Range).OrderBy(x => x.Start).ToList();
        var merged = new List<(UInt128 Start, UInt128 End)>(ranges.Count);
        foreach (var range in ranges)
            if (merged.Count > 0 && (merged[^1].End == UInt128.MaxValue || range.Start <= merged[^1].End + 1))
                merged[^1] = (merged[^1].Start, UInt128.Max(merged[^1].End, range.End));
            else merged.Add(range);
        _starts = merged.Select(x => x.Start).ToArray();
        _ends = merged.Select(x => x.End).ToArray();
    }

    /// <summary>The number of merged ranges.</summary>
    public int Ranges => _starts.Length;

    /// <summary>Whether the address is in a listed network; an unknown address is not.</summary>
    public bool Admits(IPAddress? address)
    {
        if (address is null) return false;
        var key = Key(address);
        int low = 0, high = _starts.Length - 1, found = -1;
        while (low <= high)
        {
            var middle = (low + high) >>> 1;
            if (_starts[middle] <= key)
            {
                found = middle;
                low = middle + 1;
            }
            else high = middle - 1;
        }
        return found >= 0 && key <= _ends[found];
    }

    private static (UInt128 Start, UInt128 End) Range(IPNetwork network)
    {
        var start = Key(network.BaseAddress);
        var hostBits = (network.BaseAddress.AddressFamily == AddressFamily.InterNetwork ? 32 : 128) - network.PrefixLength;
        return (start, start + (hostBits == 128 ? UInt128.MaxValue : (UInt128.One << hostBits) - 1));
    }

    private static UInt128 Key(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[16];
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            bytes[..10].Clear();
            bytes[10] = 0xff;
            bytes[11] = 0xff;
            address.TryWriteBytes(bytes[12..], out _);
        }
        else address.TryWriteBytes(bytes, out _);
        return BinaryPrimitives.ReadUInt128BigEndian(bytes);
    }
}
