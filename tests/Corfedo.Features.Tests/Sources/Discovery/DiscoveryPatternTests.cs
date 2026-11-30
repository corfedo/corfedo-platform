using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Repositories.Names;
using Corfedo.Features.Sources.Discovery;
using Corfedo.Features.Sources.Forge;

namespace Corfedo.Features.Tests.Sources.Discovery;

public sealed class DiscoveryPatternTests
{
    [Theory]
    [InlineData("acme/*", "acme/team/api", true)]
    [InlineData("*-api", "acme/team/billing-api", true)]
    [InlineData("acme/?pi", "acme/api", true)]
    [InlineData("acme/?pi", "acme/xapi", false)]
    [InlineData("ACME/Api", "acme/aPI", true)]
    [InlineData("acme/ä*", "ACME/Äbc", true)]
    [InlineData("acme/a\\*b", "acme/a*b", true)]
    [InlineData("acme/a\\*b", "acme/axb", false)]
    [InlineData("acme/a\\?", "acme/ab", false)]
    [InlineData("acme/a\\\\b", "acme/a\\b", true)]
    [InlineData("acme", "acme/api", false)]
    public void Globs_match_whole_names_case_insensitively(string pattern, string name, bool matches)
    {
        var remaining = long.MaxValue;
        Assert.Equal(matches, RepositoryGlob.Matches(name, RepositoryGlob.Compile(pattern), ref remaining));
    }

    [Theory]
    [InlineData("a\\b")] [InlineData("a\\")] [InlineData("")]
    public void Invalid_globs_are_rejected(string pattern) =>
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => RepositoryGlob.Compile(pattern)).Code);

    [Fact]
    public void Selection_applies_owner_archive_include_and_exclude_together()
    {
        static ForgeRepository Repository(string name, bool archived = false, bool disabled = false) => new()
        { ExternalRepositoryId = name, Name = name, CloneUrl = "https://forge.example/" + name + ".git", Archived = archived, Disabled = disabled,
            Fork = false, Visibility = RepositoryVisibility.Private };
        var page = new[] { Repository("acme/corfedo-api"), Repository("acme/corfedo-search"), Repository("acme/billing"),
            Repository("acme/corfedo-old", archived: true), Repository("acme/corfedo-off", disabled: true), Repository("other/corfedo-web") };
        string[] Select(string? owner, bool archived, string[] include, string[] exclude)
        {
            var patterns = new DiscoveryPatterns(include, exclude);
            return page.Where(x => DiscoveryPages.Selects(x, owner, archived, patterns)).Select(x => x.Name).ToArray();
        }
        Assert.Equal(["acme/corfedo-api", "acme/corfedo-search", "other/corfedo-web"], Select(null, false, ["*/corfedo-*"], []));
        Assert.Equal(["acme/corfedo-api", "acme/billing", "other/corfedo-web"], Select(null, false, [], ["*-search"]));
        Assert.Equal(["acme/corfedo-api", "other/corfedo-web"], Select(null, false, ["*/corfedo-*"], ["*-search"]));
        Assert.Equal(["acme/corfedo-api"], Select("acme", false, ["*/corfedo-*"], ["*-search"]));
        Assert.Equal(["acme/corfedo-api", "acme/corfedo-old"], Select("acme", true, ["ACME/CORFEDO-*"], ["*-search"]));
        Assert.Equal(["acme/corfedo-api", "acme/corfedo-search", "acme/billing"], Select("acme", false, [], []));
    }

    [Fact]
    public void The_page_budget_covers_a_full_page_of_adversarial_patterns()
    {
        var name = new string('a', 511) + "b";
        var include = Enumerable.Range(0, 20).Select(_ => string.Concat(Enumerable.Repeat("*a", 127)) + "c").ToArray();
        var exclude = Enumerable.Range(0, 20).Select(_ => string.Concat(Enumerable.Repeat("a*", 128))[..256]).ToArray();
        var patterns = new DiscoveryPatterns(include, exclude);
        for (var index = 0; index < 100; index++) Assert.False(patterns.Matches(name));
    }

    [Fact]
    public void Rule_patterns_are_canonical_and_bounded()
    {
        var rule = new SaveDiscoveryRuleRequest { ForgeConnectionId = Guid.NewGuid(), Name = "Rule", Include = [" acme/* ", "", "  ", "ACME/*", "acme/api"],
            Exclude = null }.Canonicalize();
        Assert.Equal(["acme/*", "acme/api"], rule.Include);
        Assert.Empty(rule.Exclude!);
        static FailureCode Rejected(SaveDiscoveryRuleRequest request) => Assert.Throws<OperationFailure>(() => request.Validate()).Code;
        var valid = new SaveDiscoveryRuleRequest { ForgeConnectionId = Guid.NewGuid(), Name = "Rule" };
        Assert.Equal(FailureCode.InvalidArgument, Rejected(valid with { Include = Enumerable.Range(0, 21).Select(x => "p" + x).ToArray() }));
        Assert.Equal(FailureCode.InvalidArgument, Rejected(valid with { Exclude = [new string('a', 257)] }));
        Assert.Equal(FailureCode.InvalidArgument, Rejected(valid with { Exclude = ["a\tb"] }));
        Assert.Equal(FailureCode.InvalidArgument, Rejected(valid with { Repositories = ["acme/api"], Include = ["acme/*"] }));
        Assert.Equal(["acme/*"], new PreviewDiscoveryRuleRequest { ForgeConnectionId = Guid.NewGuid(), Exclude = ["acme/*", "Acme/*"] }.Canonicalize().Exclude);
    }
}
