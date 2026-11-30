using System.Text.Json;
using Dep = Corfedo.Contracts.Dependencies;

namespace Corfedo.Channel.Api.Tests.Endpoints;

[Trait("Category", "Unit")]
public sealed class DependencyMappingTests
{
    // A row is one package version and kind of use with its uses by file; each use carries its location, contexts and what its declaration
    // states beyond its constraint, and no ordinal.
    [Fact]
    public void A_dependency_lists_its_files_and_their_uses_with_contexts()
    {
        var page = ApiMapping.ToPublic("example.test/acme/api", new Dep.ListRepositoryDependenciesResponse
        {
            State = Dep.DependencyCoverageState.Scanned, Commit = "0123456789abcdef0123456789abcdef01234567", CodeReadable = true,
            Rows =
            [
                new()
                {
                    Ecosystem = Dep.DependencyEcosystem.GithubActions, Name = "actions/checkout", CanonicalName = "actions/checkout", Origin = Dep.PackageOrigin.Action,
                    Text = "v4", Directness = Dep.DependencyDirectness.Direct,
                    Files =
                    [
                        new() { Path = ".github/workflows/ci.yml", Kind = Dep.DependencyFileKind.Manifest, Uses =
                            [new() { Location = "12", Ordinal = 3, Contexts = ["build"], Specification = new() }, new() { Location = "30", Ordinal = 4, Contexts = ["lint"] }] },
                        new() { Path = ".github/workflows/release.yml", Kind = Dep.DependencyFileKind.Manifest, Uses = [new() { Ordinal = 0, Contexts = [] }] }
                    ]
                }
            ]
        });

        var dependency = JsonSerializer.SerializeToElement(page, ApiJson.Options).GetProperty("dependencies")[0];
        Assert.Equal(["ecosystem", "name", "canonicalName", "origin", "version", "referenceKind", "directness", "kind", "files", "security"],
            dependency.EnumerateObject().Select(x => x.Name));
        var files = dependency.GetProperty("files");
        Assert.Equal([(".github/workflows/ci.yml", "manifest", "12:build 30:lint"), (".github/workflows/release.yml", "manifest", ":")],
            files.EnumerateArray().Select(f => (f.GetProperty("path").GetString(), f.GetProperty("kind").GetString(),
                string.Join(' ', f.GetProperty("uses").EnumerateArray().Select(u => $"{u.GetProperty("location").GetString()}:{string.Join(',',
                    u.GetProperty("contexts").EnumerateArray().Select(c => c.GetString()))}")))));
        Assert.Equal(["location", "contexts", "specification"], files[0].GetProperty("uses")[0].EnumerateObject().Select(x => x.Name));
        var specification = files[0].GetProperty("uses")[0].GetProperty("specification");
        Assert.Equal(["strength", "supplied", "condition"], specification.EnumerateObject().Select(x => x.Name));
        Assert.All(["strength", "supplied", "condition"], x => Assert.Equal(JsonValueKind.Null, specification.GetProperty(x).ValueKind));
        Assert.Equal(JsonValueKind.Null, files[0].GetProperty("uses")[1].GetProperty("specification").ValueKind);
    }

    // A declared use whose version another file supplies carries the strength, the supplied constraint with its source and the
    // condition the file states for it in one specification object.
    [Fact]
    public void A_declared_use_with_a_supplied_version_maps_its_specification()
    {
        var page = ApiMapping.ToPublic("example.test/acme/api", new Dep.ListRepositoryDependenciesResponse
        {
            State = Dep.DependencyCoverageState.Scanned, Commit = "0123456789abcdef0123456789abcdef01234567", CodeReadable = true,
            Rows =
            [
                new()
                {
                    Ecosystem = Dep.DependencyEcosystem.Nuget, Name = "Newtonsoft.Json", CanonicalName = "newtonsoft.json", Origin = Dep.PackageOrigin.Declared,
                    Text = "13.0.1", Directness = Dep.DependencyDirectness.Direct,
                    Files =
                    [
                        new() { Path = "src/App/App.csproj", Kind = Dep.DependencyFileKind.Manifest, Uses =
                        [
                            new()
                            {
                                Location = "9", Ordinal = 0, Contexts = [], Specification = new()
                                {
                                    Strength = Dep.DependencyStrength.Minimum, Version = "13.0.1",
                                    Supplied = new() { Value = "13.0.1", Path = "Directory.Packages.props" },
                                    Condition = "'$(Configuration)' == 'Release'"
                                }
                            }
                        ] }
                    ]
                }
            ]
        });

        var specification = JsonSerializer.SerializeToElement(page, ApiJson.Options)
            .GetProperty("dependencies")[0].GetProperty("files")[0].GetProperty("uses")[0].GetProperty("specification");
        Assert.Equal("minimum", specification.GetProperty("strength").GetString());
        var supplied = specification.GetProperty("supplied");
        Assert.Equal(("13.0.1", "Directory.Packages.props", JsonValueKind.Null),
            (supplied.GetProperty("value").GetString(), supplied.GetProperty("path").GetString(), supplied.GetProperty("property").ValueKind));
        Assert.Equal(["value", "path", "property"], supplied.EnumerateObject().Select(x => x.Name));
        Assert.Equal("'$(Configuration)' == 'Release'", specification.GetProperty("condition").GetString());
        Assert.False(specification.TryGetProperty("version", out _));
    }

    // A dependency's security names whether advisories are matched against it or why not.
    [Theory]
    [InlineData(Dep.AdvisoryCheck.Checked, "checked")]
    [InlineData(Dep.AdvisoryCheck.CommitOrDigestPin, "commitOrDigestPin")]
    [InlineData(Dep.AdvisoryCheck.NotRecordedByLockfile, "notRecordedByLockfile")]
    public void A_dependency_names_its_advisory_check(Dep.AdvisoryCheck check, string expected)
    {
        var page = ApiMapping.ToPublic("example.test/acme/api", new Dep.ListRepositoryDependenciesResponse
        {
            State = Dep.DependencyCoverageState.Scanned, SecurityState = Corfedo.Contracts.Vulnerabilities.RepositorySecurityState.Scanned,
            Commit = "0123456789abcdef0123456789abcdef01234567", CodeReadable = true,
            Rows =
            [
                new()
                {
                    Ecosystem = Dep.DependencyEcosystem.GithubActions, Name = "actions/checkout", CanonicalName = "actions/checkout", Origin = Dep.PackageOrigin.Action,
                    Text = "v4", Directness = Dep.DependencyDirectness.Direct,
                    Security = new() { Check = check, OpenFindings = 0, UncertainFindings = 0 },
                    Files = [new() { Path = ".github/workflows/ci.yml", Kind = Dep.DependencyFileKind.Manifest, Uses = [new() { Ordinal = 0, Contexts = [] }] }]
                }
            ]
        });

        var security = JsonSerializer.SerializeToElement(page, ApiJson.Options).GetProperty("dependencies")[0].GetProperty("security");
        Assert.Equal(expected, security.GetProperty("check").GetString());
        Assert.False(security.TryGetProperty("checked", out _));
    }
}
