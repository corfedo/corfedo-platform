using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Repositories.Catalogue;

namespace Corfedo.Features.Tests.Repositories.Catalogue;

[Trait("Category", "Unit")]
public sealed class ForgeWebUrlsTests
{
    [Fact]
    public void Each_provider_has_its_file_url_patterns()
    {
        AssertFile("https://github.com/owner/repo/blob/{commit}/{path}", "#L{start}-L{end}", ForgeProvider.GitHub, "https://github.com/", "owner/repo");
        AssertFile("https://gitlab.example/group/sub/repo/-/blob/{commit}/{path}", "#L{start}-{end}", ForgeProvider.GitLab, "https://gitlab.example", "group/sub/repo");
        AssertFile("https://bitbucket.org/team/repo/src/{commit}/{path}", "#lines-{start}:{end}", ForgeProvider.BitbucketCloud, "https://bitbucket.org", "team/repo");
        AssertFile("http://forge.example:3000/git/owner/repo/src/commit/{commit}/{path}", "#L{start}-L{end}", ForgeProvider.Forgejo,
            "http://forge.example:3000/git/", "owner/repo");
        AssertFile("https://gitea.example/owner/repo/src/commit/{commit}/{path}", "#L{start}-L{end}", ForgeProvider.Gitea, "https://gitea.example", "owner/repo");
        AssertFile("https://dev.azure.com/org/My%20Project/_git/repo?path=/{path}&version=GC{commit}",
            "&line={start}&lineEnd={end}&lineStartColumn=1&lineEndColumn=1&lineStyle=plain&_a=contents", ForgeProvider.AzureDevOps,
            "https://dev.azure.com", "org/My Project/repo");
        Assert.Null(ForgeWebUrls.File(ForgeProvider.AzureDevOps, "https://dev.azure.com", "org/project"));
        Assert.Null(ForgeWebUrls.File(ForgeProvider.GenericGit, "https://git.example", "owner/repo"));
    }

    private static void AssertFile(string file, string anchor, ForgeProvider provider, string origin, string name)
    {
        var url = ForgeWebUrls.File(provider, origin, name);
        Assert.Equal(file, url?.File);
        Assert.Equal(file + anchor, url?.Lines);
    }

    [Fact]
    public void Each_provider_has_its_repository_url_form()
    {
        Assert.Equal("https://github.com/owner/my%20repo", ForgeWebUrls.Repository(ForgeProvider.GitHub, "https://github.com/", "owner/my repo"));
        Assert.Equal("http://forge.example:3000/git/owner/repo", ForgeWebUrls.Repository(ForgeProvider.Forgejo, "http://forge.example:3000/git/", "owner/repo"));
        Assert.Equal("https://dev.azure.com/org/My%20Project/_git/repo", ForgeWebUrls.Repository(ForgeProvider.AzureDevOps, "https://dev.azure.com", "org/My Project/repo"));
        Assert.Null(ForgeWebUrls.Repository(ForgeProvider.AzureDevOps, "https://dev.azure.com", "org/repo"));
        Assert.Null(ForgeWebUrls.Repository(ForgeProvider.GenericGit, "https://git.example", "owner/repo"));
        Assert.Null(ForgeWebUrls.Repository(ForgeProvider.GitHub, "javascript:alert(1)", "owner/repo"));
        Assert.Null(ForgeWebUrls.Repository(ForgeProvider.GitHub, "https://github.com", "owner/../repo"));
    }

    [Fact]
    public void Name_segments_and_braces_are_escaped()
    {
        Assert.Equal("https://github.com/owner/my%20repo%7Bx%7D/blob/{commit}/{path}", ForgeWebUrls.File(ForgeProvider.GitHub, "https://github.com", "owner/my repo{x}")?.File);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("github.com")]
    [InlineData("/github.com")]
    [InlineData("ftp://github.com")]
    [InlineData("https://user:secret@github.com")]
    [InlineData("https://github.com?a=1")]
    [InlineData("https://github.com#top")]
    [InlineData("")]
    public void Origins_other_than_plain_http_and_https_yield_no_url(string origin) =>
        Assert.Null(ForgeWebUrls.File(ForgeProvider.GitHub, origin, "owner/repo"));

    [Theory]
    [InlineData("owner//repo")]
    [InlineData("owner/./repo")]
    [InlineData("owner/../repo")]
    [InlineData("")]
    public void Empty_and_dot_name_segments_yield_no_url(string name) =>
        Assert.Null(ForgeWebUrls.File(ForgeProvider.GitHub, "https://github.com", name));
}
