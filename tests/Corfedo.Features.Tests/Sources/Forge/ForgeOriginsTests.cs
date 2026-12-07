using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Forge;

namespace Corfedo.Features.Tests.Sources.Forge;

public sealed class ForgeOriginsTests
{
    [Theory]
    [InlineData("https://Git.Example.com/", "https://git.example.com")]
    [InlineData(" https://git.example.com:443 ", "https://git.example.com")]
    [InlineData("HTTPS://git.example.com:8443", "https://git.example.com:8443")]
    [InlineData("https://bücher.example", "https://xn--bcher-kva.example")]
    [InlineData("https://gitlab", "https://gitlab")]
    public void Origins_are_canonical(string origin, string expected) => Assert.Equal(expected, ForgeOrigins.Canonical(origin));

    [Theory]
    [InlineData("http://git.example.com")] [InlineData("https://git.example.com/gitea")] [InlineData("https://git.example.com/./")]
    [InlineData("https://git.example.com?a=1")] [InlineData("https://git.example.com#top")] [InlineData("https://user@git.example.com")]
    [InlineData("https://git.example.com:0")] [InlineData("git.example.com")] [InlineData("")]
    public void Origins_without_an_https_root_are_rejected(string origin) => Assert.Equal("Enter the server's https address without a path, for example https://git.example.com.",
        Assert.Throws<OperationFailure>(() => ForgeOrigins.Canonical(origin)).Message);

    // Uri parses 2130706433, 0x7f.1 and 127.1 as IPv4 addresses, so the host type check covers numeric forms.
    [Theory]
    [InlineData("https://10.0.0.1")] [InlineData("https://[::1]")] [InlineData("https://2130706433")] [InlineData("https://0x7f.1")]
    [InlineData("https://127.1")] [InlineData("https://localhost")] [InlineData("https://LOCALHOST:8443")] [InlineData("https://git.localhost")]
    [InlineData("https://git.example.com.")] [InlineData("https://-git.example.com")]
    public void Ip_literals_and_localhost_are_rejected(string origin) => Assert.Equal("IP addresses and localhost are not accepted. Use the server's DNS name.",
        Assert.Throws<OperationFailure>(() => ForgeOrigins.Canonical(origin)).Message);

    [Theory]
    [InlineData(ForgeProvider.GitHub, "https://github.com", "https://api.github.com/")]
    [InlineData(ForgeProvider.GitHub, "https://github.example.com", "https://github.example.com/api/v3/")]
    [InlineData(ForgeProvider.GitLab, "https://gitlab.com", "https://gitlab.com/api/v4/")]
    [InlineData(ForgeProvider.GitLab, "https://gitlab.example.com:8443", "https://gitlab.example.com:8443/api/v4/")]
    [InlineData(ForgeProvider.Gitea, "https://gitea.example.com", "https://gitea.example.com/api/v1/")]
    [InlineData(ForgeProvider.Forgejo, "https://codeberg.org", "https://codeberg.org/api/v1/")]
    [InlineData(ForgeProvider.Gerrit, "https://review.opendev.org", "https://review.opendev.org/a/")]
    [InlineData(ForgeProvider.BitbucketCloud, "https://bitbucket.org", "https://api.bitbucket.org/2.0/")]
    [InlineData(ForgeProvider.AzureDevOps, "https://dev.azure.com/", "https://dev.azure.com/")]
    public void Api_bases_follow_from_provider_and_origin(ForgeProvider provider, string origin, string apiBase)
    {
        var resolved = new ForgeOrigins().Get(provider, origin);
        Assert.Equal((provider, origin.TrimEnd('/'), apiBase), (resolved.Provider, resolved.Origin, resolved.ApiBase.AbsoluteUri));
    }

    [Fact]
    public void Cloud_only_providers_and_defaults_are_enforced()
    {
        var origins = new ForgeOrigins();
        Assert.Throws<OperationFailure>(() => origins.Get(ForgeProvider.BitbucketCloud, "https://bitbucket.example.com"));
        Assert.Throws<OperationFailure>(() => origins.Get(ForgeProvider.AzureDevOps, "https://tfs.example.com"));
        Assert.Throws<OperationFailure>(() => origins.Get(ForgeProvider.GenericGit, "https://git.example.com"));
        Assert.Equal(["https://github.com", "https://gitlab.com", "https://bitbucket.org", "https://dev.azure.com"],
            new[] { ForgeProvider.GitHub, ForgeProvider.GitLab, ForgeProvider.BitbucketCloud, ForgeProvider.AzureDevOps }.Select(x => origins.Default(x).Origin));
        Assert.Throws<OperationFailure>(() => origins.Default(ForgeProvider.Gitea));
        Assert.Throws<OperationFailure>(() => origins.Default(ForgeProvider.Forgejo));
        Assert.Equal("https://127.0.0.1:9/api/", new ForgeOrigins((_, _) => "https://127.0.0.1:9/api/").Get(ForgeProvider.Gitea, "https://gitea.example.com").ApiBase.AbsoluteUri);
    }
}
