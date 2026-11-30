using System.Net;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Identity.NetworkPolicies;

namespace Corfedo.Identity.Tests.NetworkPolicies;

[Trait("Category", "Unit")]
public sealed class NetworkAllowListTests
{
    [Theory]
    [InlineData("10.0.0.0/8", "10.0.0.0/8")]
    [InlineData("203.0.113.10", "203.0.113.10/32")]
    [InlineData("2001:DB8::/32", "2001:db8::/32")]
    [InlineData("2001:db8::1", "2001:db8::1/128")]
    public void Entries_are_stored_in_canonical_form(string entry, string canonical) =>
        Assert.Equal([canonical], NetworkAllowlists.Format(NetworkAllowlists.Parse([entry], NetworkAllowlists.MaximumKeyEntries)));

    [Theory]
    [InlineData("10.0.0.1/8")] // host bits
    [InlineData("0.0.0.0/0")]
    [InlineData("::/0")]
    [InlineData("10")] // shorthand IPv4
    [InlineData("010.0.0.1")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/+8")]
    [InlineData(" 10.0.0.0/8")]
    [InlineData("::ffff:10.0.0.0/104")] // IPv4-mapped IPv6 duplicates the IPv4 space
    [InlineData("::/64")] // contains the IPv4-mapped range
    [InlineData("fe80::1%1")]
    [InlineData("example.com")]
    [InlineData("")]
    public void Invalid_entries_are_rejected(string entry) =>
        Assert.Equal(FailureCode.InvalidArgument,
            Assert.Throws<OperationFailure>(() => NetworkAllowlists.Parse([entry], NetworkAllowlists.MaximumKeyEntries)).Code);

    [Fact]
    public void Lists_must_be_non_empty_distinct_and_within_their_limit()
    {
        Assert.Throws<OperationFailure>(() => NetworkAllowlists.Parse([], NetworkAllowlists.MaximumKeyEntries));
        Assert.Throws<OperationFailure>(() => NetworkAllowlists.Parse(["10.0.0.1", "10.0.0.1/32"], NetworkAllowlists.MaximumKeyEntries));
        var many = Enumerable.Range(0, NetworkAllowlists.MaximumKeyEntries + 1).Select(i => $"10.0.{i}.0/24").ToArray();
        Assert.Throws<OperationFailure>(() => NetworkAllowlists.Parse(many, NetworkAllowlists.MaximumKeyEntries));
        Assert.Equal(many.Length, NetworkAllowlists.Parse(many, NetworkAllowlists.MaximumWorkspaceEntries).Length);
    }

    [Fact]
    public void Ranges_match_ipv4_ipv6_and_ipv4_mapped_addresses_and_merge_adjacent_networks()
    {
        var list = new NetworkAllowList(NetworkAllowlists.Parse(["10.0.0.0/24", "10.0.1.0/24", "10.0.0.128/25", "2001:db8::/32", "192.0.2.7"], 256));
        Assert.Equal(3, list.Ranges);
        foreach (var allowed in new[] { "10.0.0.0", "10.0.1.255", "::ffff:10.0.1.2", "2001:db8:ffff::1", "192.0.2.7" })
            Assert.True(list.Admits(IPAddress.Parse(allowed)), allowed);
        foreach (var refused in new[] { "10.0.2.0", "9.255.255.255", "2001:db9::", "192.0.2.8", "::ffff:192.0.2.8" })
            Assert.False(list.Admits(IPAddress.Parse(refused)), refused);
        Assert.False(list.Admits(null));
    }

    [Fact]
    public void Ranges_agree_with_network_containment_over_random_lists()
    {
        var random = new Random(17);
        for (var round = 0; round < 50; round++)
        {
            var networks = Enumerable.Range(0, random.Next(1, 40)).Select(_ => random.Next(4) == 0
                ? new IPNetwork(IPAddress.Parse($"2001:db8:{random.Next(0, 16):x}::"), 48)
                : new IPNetwork(IPAddress.Parse($"10.{random.Next(0, 4)}.{random.Next(0, 256) & ~3}.0"), 22 + random.Next(0, 9) / 8 * 2))
                .Select(x => new IPNetwork(x.BaseAddress, x.PrefixLength)).Distinct().ToArray();
            var list = new NetworkAllowList(networks);
            for (var probe = 0; probe < 200; probe++)
            {
                var address = random.Next(4) == 0 ? IPAddress.Parse($"2001:db8:{random.Next(0, 18):x}::{random.Next(1, 9)}")
                    : IPAddress.Parse($"10.{random.Next(0, 5)}.{random.Next(0, 256)}.{random.Next(0, 256)}");
                Assert.Equal(networks.Any(x => x.Contains(address)), list.Admits(address));
            }
        }
    }

    [Fact]
    public void Workspace_and_key_lists_intersect()
    {
        var workspace = new TenantNetworkAccess { Workspace = new(NetworkAllowlists.Parse(["10.0.0.0/8"], 256)) };
        var key = new NetworkAllowList(NetworkAllowlists.Parse(["10.20.0.0/16"], 32));
        Assert.Null(NetworkAccess.Denial(workspace, key, IPAddress.Parse("10.20.1.1")));
        Assert.Equal(NetworkAccess.KeyDenied, NetworkAccess.Denial(workspace, key, IPAddress.Parse("10.30.1.1")));
        Assert.Equal(NetworkAccess.WorkspaceDenied, NetworkAccess.Denial(workspace, key, IPAddress.Parse("192.0.2.1")));
        Assert.Equal(NetworkAccess.KeyDenied, NetworkAccess.Denial(TenantNetworkAccess.Unrestricted, key, IPAddress.Parse("192.0.2.1")));
        Assert.Null(NetworkAccess.Denial(TenantNetworkAccess.Unrestricted, null, null));
        Assert.Equal(NetworkAccess.WorkspaceDenied, NetworkAccess.Denial(workspace, null, null));
    }
}
