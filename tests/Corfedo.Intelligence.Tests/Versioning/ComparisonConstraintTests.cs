using Corfedo.Intelligence.Dependencies;
using Corfedo.Intelligence.Versioning;

namespace Corfedo.Intelligence.Tests.Versioning;

[Trait("Category", "Unit")]
public sealed class ComparisonConstraintTests
{
    private static DeclaredConstraint Parse(VersionScheme scheme, string text, RangeOperators operators = RangeOperators.None) =>
        DeclaredConstraint.Comparison(scheme, text, operators, out _) ?? throw new InvalidOperationException($"'{text}' does not parse");

    private static string Admitted(VersionScheme scheme, string text, string versions, RangeOperators operators = RangeOperators.None)
    {
        var constraint = Parse(scheme, text, operators);
        return string.Join(' ', versions.Split(' ').Where(constraint.Admits));
    }

    // Exact means equal under the ecosystem's comparer, not equal text.
    [Theory]
    [InlineData("maven", "1.0", "1.0.0")]
    [InlineData("maven", "1.0.RC1", "1.0-rc1")]
    [InlineData("nuget", "13.0.3", "13.0.3+build.7")]
    [InlineData("composer", "6.4.1", "v6.4.1")]
    [InlineData("composer", "6.4.1.0", "6.4.1")]
    [InlineData("go", "0.9.1", "v0.9.1")]
    [InlineData("go", "v0.9.1", "v0.9.1")]
    [InlineData("pep440", "=1.2", "1.2.0")]
    [InlineData("rubygems", "7.1", "7.1.0")]
    public void Exact_versions_are_equal_under_the_comparer(string scheme, string text, string installed)
    {
        Assert.True(Parse(Scheme(scheme), text).Admits(installed));
        Assert.False(Parse(Scheme(scheme), "!=" + text.TrimStart('=')).Admits(installed));
    }

    // Bounds order prereleases and post-releases like any other version, as advisory ranges do.
    [Fact]
    public void Comparisons_order_prereleases_as_versions()
    {
        const string semver = "1.9.0 2.0.0-rc.1 2.0.0 2.17.0 2.17.1-beta 2.17.1";
        Assert.Equal("1.9.0 2.0.0-rc.1", Admitted(VersionSchemes.SemVer, "<2.0.0", semver));
        Assert.Equal("2.0.0 2.17.0 2.17.1-beta", Admitted(VersionSchemes.SemVer, ">=2.0.0,<2.17.1", semver));
        Assert.Equal("1.0.post1 1.1rc1 1.1", Admitted(VersionSchemes.Pep440, ">1.0", "0.9 1.0 1.0.post1 1.1rc1 1.1"));
        Assert.Equal("2.0-alpha-1 2.0", Admitted(VersionSchemes.Maven, ">=2.0-alpha-1", "1.9 2.0-alpha-1 2.0"));
    }

    // A PEP 440 bound without a local label admits every label of its version; a bound with one names that build.
    [Fact]
    public void Pep440_bounds_ignore_a_local_label_they_do_not_name()
    {
        const string torch = "2.9.0+cpu 2.9.1 2.9.1+cpu 2.9.1+cu128 2.9.2+cpu";
        Assert.Equal("2.9.1 2.9.1+cpu 2.9.1+cu128", Admitted(VersionSchemes.Pep440, "2.9.1", torch));
        Assert.Equal("2.9.0+cpu 2.9.1 2.9.1+cpu 2.9.1+cu128", Admitted(VersionSchemes.Pep440, "<=2.9.1", torch));
        Assert.Equal("2.9.2+cpu", Admitted(VersionSchemes.Pep440, ">2.9.1", torch));
        Assert.Equal("2.9.0+cpu 2.9.2+cpu", Admitted(VersionSchemes.Pep440, "!=2.9.1", torch));
        Assert.Equal("2.9.1+cpu", Admitted(VersionSchemes.Pep440, "2.9.1+cpu", torch));
        Assert.Equal("2.9.1 2.9.1+cpu 2.9.1+cu128", Admitted(VersionSchemes.Pep440, "2.9.1.*", torch));
    }

    // A bound of one or two components that the scheme does not parse is padded with zeros; an exact one is refused and named.
    [Fact]
    public void Partial_bounds_are_padded_and_partial_exact_versions_are_named()
    {
        Assert.Equal("1.2.0 1.3.0 2.0.0", Admitted(VersionSchemes.SemVer, ">=1.2", "1.1.9 1.2.0-rc.1 1.2.0 1.3.0 2.0.0"));
        Assert.Equal("1.9.9 2.0.0-rc.1", Admitted(VersionSchemes.SemVer, "<2", "1.9.9 2.0.0-rc.1 2.0.0"));
        Assert.Equal("v0.10.0", Admitted(VersionSchemes.Go, ">=v0.10", "v0.9.1 v0.10.0"));
        Assert.Null(DeclaredConstraint.Comparison(VersionSchemes.SemVer, "1.2", RangeOperators.None, out var partial));
        Assert.Equal("1.2", partial);
        Assert.Null(DeclaredConstraint.Comparison(VersionSchemes.SemVer, ">=1.0.0,!=2", RangeOperators.None, out partial));
        Assert.Equal("2", partial);
        Assert.Null(DeclaredConstraint.Comparison(VersionSchemes.SemVer, ">=1.2.3.4", RangeOperators.None, out partial));
        Assert.Null(partial);
    }

    // A series admits versions whose leading numeric components start with its own, prereleases of the series included and
    // prereleases of the next series excluded; != takes the complement.
    [Fact]
    public void Series_match_leading_components()
    {
        const string versions = "2.16.9 2.17.0-rc1 2.17.0 2.17.5 2.18.0-rc1 2.18.0";
        Assert.Equal("2.17.0-rc1 2.17.0 2.17.5", Admitted(VersionSchemes.Maven, "2.17.*", versions));
        Assert.Equal("2.16.9 2.18.0-rc1 2.18.0", Admitted(VersionSchemes.Maven, "!=2.17.*", versions));
        Assert.Equal("v1.2.0 v1.9.3", Admitted(VersionSchemes.Go, "v1.*", "v0.9.0 v1.2.0 v1.9.3 v2.0.0"));
        Assert.Equal("1.0 1.0.1", Admitted(VersionSchemes.Pep440, "=1.0.*", "0.9 1.0 1.0.1 1.1"));
        Assert.Null(DeclaredConstraint.Comparison(VersionSchemes.SemVer, ">=1.*", RangeOperators.None, out _));
        Assert.Null(DeclaredConstraint.Comparison(VersionSchemes.SemVer, "1.x.*", RangeOperators.None, out _));
    }

    // , binds tighter than ||; whitespace around operators and separators is ignored, so advisory ranges parse as copied; an
    // empty intersection admits nothing.
    [Fact]
    public void Clauses_join_with_comma_and_alternatives_with_bars()
    {
        const string versions = "0.9.0 1.0.0 1.5.0 2.0.0 2.5.0 3.0.0";
        Assert.Equal("0.9.0 2.0.0 2.5.0", Admitted(VersionSchemes.SemVer, "<1.0.0||>=2.0.0,<3.0.0", versions));
        Assert.Equal("1.0.0 1.5.0", Admitted(VersionSchemes.SemVer, ">= 1.0.0, < 2.0.0", versions));
        Assert.Equal("1.0.0 2.5.0", Admitted(VersionSchemes.SemVer, "= 1.0.0 || = 2.5.0", versions));
        Assert.Equal("", Admitted(VersionSchemes.SemVer, ">2.0.0,<1.0.0", versions));
        foreach (var malformed in new[] { "", ">=1.0.0,", "||1.0.0", ">=", "1.0.0 2.0.0", ">=1.0.0 <2.0.0" })
            Assert.Null(DeclaredConstraint.Comparison(VersionSchemes.SemVer, malformed, RangeOperators.None, out _));
    }

    // Advisory ranges as GitHub publishes them parse under each ecosystem's comparer.
    [Theory]
    [InlineData("semver", ">= 2.0.0, < 2.17.1", "2.10.3", true)]
    [InlineData("semver", "< 0.65", "0.64.2", true)]
    [InlineData("pep440", ">= 4.0a1, < 4.2.22", "4.1.9", true)]
    [InlineData("pep440", "= 1.14.0", "1.14", true)]
    [InlineData("maven", ">= 2.13.0, <= 2.13.4.1", "2.13.4.2", false)]
    [InlineData("nuget", ">= 6.0.0-preview.1, < 6.0.3", "6.0.0-rc.2", true)]
    [InlineData("go", "< 0.0.0-20231127180814-3a041ad873d4", "0.0.0-20230101000000-abcdefabcdef", true)]
    [InlineData("rubygems", ">= 7.1.0, < 7.1.3.1", "7.1.3", true)]
    [InlineData("composer", ">= 5.4.0, < 5.4.31", "v5.4.30", true)]
    [InlineData("action-release", "<= 45.0.7", "45.0.7", true)]
    public void Advisory_ranges_parse_as_copied(string scheme, string text, string installed, bool admitted) =>
        Assert.Equal(admitted, Parse(Scheme(scheme), text).Admits(installed));

    // A version token starts with a digit, optionally after v, and holds no grammar characters, so a scheme that parses any text
    // never reads an interval or an operator as a version.
    // A release series lies inside a constraint, outside it, or across it; prerelease bounds count by their release numbers.
    [Theory]
    [InlineData("4", ">=4", true)]
    [InlineData("4", "4.*", true)]
    [InlineData("4", ">=4.0.0-beta.1", true)]
    [InlineData("4", "<5.0.0-beta.1", true)]
    [InlineData("4", "<4||>=5", false)]
    [InlineData("4", "!=4.*", false)]
    [InlineData("4", "<4.2", null)]
    [InlineData("4", ">4.0.0", null)]
    [InlineData("4", "4.1.*", null)]
    [InlineData("4", "<4.0.0.1", null)]
    [InlineData("4.1", ">=4.1,<4.2", true)]
    [InlineData("4.1", "!=4.1.1", null)]
    [InlineData("4.1", "4.2.*||<4.1", false)]
    public void Release_series_relate_to_constraints_exactly(string series, string text, bool? expected) =>
        Assert.Equal(expected, Parse(PackageEcosystems.Of(Corfedo.Data.Entities.Intelligence.DependencyEcosystem.GithubActions).TextOrder!, text).AdmitsSeries([.. series.Split('.').Select(System.Numerics.BigInteger.Parse)]));

    [Fact]
    public void Version_tokens_hold_no_grammar_characters()
    {
        foreach (var text in new[] { "[32,33)", ">=[32", "(,1.0]", "^1.2", "~1.2", "~>1.2", "RELEASE", ">=latest", "1.0 || ", "*" })
            Assert.Null(DeclaredConstraint.Comparison(VersionSchemes.Maven, text, RangeOperators.None, out _));
    }

    // Range operators name the ecosystem's own sets: the operand as the lowest version and a series as the upper limit.
    [Fact]
    public void Range_operators_follow_their_ecosystem()
    {
        const string versions = "0.0.3 0.0.4 0.2.3 0.2.9 0.3.0 1.1.0 1.2.0 1.2.3 1.2.9 1.3.0 1.9.0 2.0.0-rc.1 2.0.0";
        Assert.Equal("1.2.3 1.2.9 1.3.0 1.9.0", Admitted(VersionSchemes.SemVer, "^1.2.3", versions, RangeOperators.Cargo));
        Assert.Equal("0.2.3 0.2.9", Admitted(VersionSchemes.SemVer, "^0.2.3", versions, RangeOperators.Cargo));
        Assert.Equal("0.0.3", Admitted(VersionSchemes.SemVer, "^0.0.3", versions, RangeOperators.Cargo));
        Assert.Equal("1.2.0 1.2.3 1.2.9", Admitted(VersionSchemes.SemVer, "~1.2", versions, RangeOperators.Cargo));
        Assert.Equal("1.1.0 1.2.0 1.2.3 1.2.9 1.3.0 1.9.0", Admitted(VersionSchemes.SemVer, "~1", versions, RangeOperators.Cargo));
        Assert.Equal("1.2.3 1.2.9", Admitted(VersionSchemes.SemVer, "^1.2.3,<1.3", versions, RangeOperators.Cargo));
        Assert.Equal("0.0.3 0.0.4", Admitted(VersionSchemes.SemVer, "^0.0.3", versions, RangeOperators.Pub));
        Assert.Equal("1.2.3 1.2.9 1.3.0 1.9.0", Admitted(VersionSchemes.SemVer, "^1.2.3", versions, RangeOperators.Pub));

        const string composer = "1.1.0 1.2.0 1.2.3 1.2.9 1.3.0 2.0.0-RC1 2.0.0";
        Assert.Equal("1.2.0 1.2.3 1.2.9 1.3.0", Admitted(VersionSchemes.Composer, "~1.2", composer, RangeOperators.Composer));
        Assert.Equal("1.2.3 1.2.9", Admitted(VersionSchemes.Composer, "~1.2.3", composer, RangeOperators.Composer));
        Assert.Equal("1.2.0 1.2.3 1.2.9 1.3.0 2.0.0", Admitted(VersionSchemes.Composer, "^1.2 || ^2.0", composer, RangeOperators.Composer));

        const string gems = "7.0.8 7.1.0 7.1.3 7.1.3.4 7.2.0 8.0.0";
        Assert.Equal("7.1.0 7.1.3 7.1.3.4 7.2.0", Admitted(VersionSchemes.RubyGems, "~>7.1", gems, RangeOperators.Pessimistic));
        Assert.Equal("7.1.3 7.1.3.4", Admitted(VersionSchemes.RubyGems, "~> 7.1.3", gems, RangeOperators.Pessimistic));

        Assert.Null(DeclaredConstraint.Comparison(VersionSchemes.SemVer, "~1.2", RangeOperators.Pub, out _));
        Assert.Null(DeclaredConstraint.Comparison(VersionSchemes.SemVer, "~>1.2", RangeOperators.Cargo, out _));
        Assert.Null(DeclaredConstraint.Comparison(VersionSchemes.SemVer, "^1.2", RangeOperators.None, out _));
    }

    // Maven and NuGet intervals: each bracket restriction is one alternative.
    [Fact]
    public void Intervals_are_alternatives_of_bounds()
    {
        string Interval(VersionScheme scheme, string text, string versions) =>
            string.Join(' ', versions.Split(' ').Where(DeclaredConstraint.Interval(scheme, text)!.Admits));
        const string maven = "0.9 1.0 1.5 2.0-rc1 2.0 3.0 3.1";
        Assert.Equal("1.0 1.5 2.0-rc1", Interval(VersionSchemes.Maven, "[1.0,2.0)", maven));
        Assert.Equal("0.9 1.0", Interval(VersionSchemes.Maven, "(,1.0]", maven));
        Assert.Equal("1.0", Interval(VersionSchemes.Maven, "[1.0.0]", maven));
        Assert.Equal("1.0 1.5 2.0-rc1 3.0 3.1", Interval(VersionSchemes.Maven, "[1.0,2.0), [3.0,)", maven));
        Assert.Equal("13.0.1 13.0.3", Interval(VersionSchemes.NuGet, "[13.0,14.0)", "12.0.3 13.0.1 13.0.3 14.0.0"));
        foreach (var malformed in new[] { "[1.0,2.0", "[1.0)", "[,]", "[1.0,2.0,3.0]", "1.0", "[1.0,2.0) x", "[>=1,2)" })
            Assert.Null(DeclaredConstraint.Interval(VersionSchemes.Maven, malformed));
    }

    private static VersionScheme Scheme(string name) => name switch
    {
        "semver" => VersionSchemes.SemVer, "go" => VersionSchemes.Go, "pep440" => VersionSchemes.Pep440, "maven" => VersionSchemes.Maven,
        "nuget" => VersionSchemes.NuGet, "rubygems" => VersionSchemes.RubyGems, "composer" => VersionSchemes.Composer,
        "action-release" => VersionSchemes.ActionRelease, _ => throw new ArgumentOutOfRangeException(nameof(name))
    };
}
