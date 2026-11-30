using Corfedo.Runtime.Hosting;

namespace Corfedo.Runtime.Tests.Hosting;

[Trait("Category", "Unit")]
public sealed class HostingOptionsTests
{
    private static readonly HostingOptions Multi = new()
    {
        Mode = HostingMode.MultiTenant, BaseDomain = "corfedo.test", FinderOrigin = new("https://app.corfedo.test/"), ReservedSlugs = ["mx"]
    };

    [Theory]
    [InlineData("tenant-a.corfedo.test", true)]
    [InlineData("Tenant-A.corfedo.test", true)]
    [InlineData("app.corfedo.test", true)]
    // Reserved names, built-in or configured, have their own DNS records and are served elsewhere.
    [InlineData("clients.corfedo.test", false)]
    [InlineData("www.corfedo.test", false)]
    [InlineData("mx.corfedo.test", false)]
    [InlineData("corfedo.test", false)]
    [InlineData("a.tenant-a.corfedo.test", false)]
    [InlineData("example.com", false)]
    public void Multi_tenant_installations_serve_the_finder_and_unreserved_workspace_labels(string host, bool served) =>
        Assert.Equal(served, Multi.Serves(host));

    [Fact]
    public void Single_tenant_installations_serve_only_their_public_host()
    {
        var single = new HostingOptions { Mode = HostingMode.SingleTenant, PublicOrigin = new("https://code.example.com/") };
        Assert.True(single.Serves("code.example.com"));
        Assert.False(single.Serves("other.example.com"));
    }
}
