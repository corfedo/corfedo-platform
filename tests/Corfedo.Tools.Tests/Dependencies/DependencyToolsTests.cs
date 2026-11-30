using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Tools.Tests.Records;

namespace Corfedo.Tools.Tests.Dependencies;

/// <summary>list_dependencies and find_package: name resolution, requests, record lines and file items.</summary>
[Trait("Category", "Unit")]
public sealed class DependencyToolsTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567", Repository = "example.test/acme/api";

    private static RepositoryDependencyRow Row(string name, string text, RepositoryDependencyFile[] files, PackageOrigin origin = PackageOrigin.Installed,
        DependencyDirectness directness = DependencyDirectness.Transitive, DependencyKind? kind = null, RepositoryDependencySecurity? security = null,
        DependencyEcosystem ecosystem = DependencyEcosystem.Npm) => new()
    {
        Ecosystem = ecosystem, Name = name, CanonicalName = name, Origin = origin, Text = text, Directness = directness, Kind = kind, Files = files,
        Security = security
    };

    private static RepositoryDependencyFile File(string path, params (string? Location, string[] Contexts)[] uses) => new()
    {
        Path = path, Kind = DependencyFileKind.Lockfile, Uses = [.. uses.Select((x, i) => new RepositoryDependencyUse { Location = x.Location, Ordinal = i, Contexts = x.Contexts })]
    };

    private static FakeGateway Resolving(RepositoryPermissions expected) => new FakeGateway().On<ResolveRepositoriesRequest, ResolveRepositoriesResponse>(x =>
    {
        Assert.Equal(expected, x.Permission);
        return new() { Addresses = [new() { RepositoryId = 7, Name = Repository }] };
    });

    // A failed analysis names its error, and a partial one the gaps that can hide a use, in the text and the record.
    [Fact]
    public async Task List_dependencies_states_the_failure_and_the_gaps()
    {
        var failed = Resolving(RepositoryPermissions.DependenciesRead).On<ListRepositoryDependenciesRequest, ListRepositoryDependenciesResponse>(_ => new()
        {
            State = DependencyCoverageState.Failed, Error = "invalid_artifact", CodeReadable = true, Rows = []
        });
        var output = Assert.IsType<ToolOutput>(await failed.CallAsync("list_dependencies", """{"repository":"api"}"""));
        Assert.Contains("dependencies: failed (invalid_artifact)\nno dependencies\n", output.Render(null));
        Assert.Equal("invalid_artifact", (string?)System.Text.Json.Nodes.JsonNode.Parse(ScriptJson.Of(output))!["error"]);

        var partial = Resolving(RepositoryPermissions.DependenciesRead).On<ListRepositoryDependenciesRequest, ListRepositoryDependenciesResponse>(_ => new()
        {
            State = DependencyCoverageState.Partial, Commit = Commit, CodeReadable = true, Rows = [],
            Gaps = [new() { Ecosystem = DependencyEcosystem.Npm, Kind = DependencyCoverageGap.FilesNotParsed, Files = 1, Repositories = 1 },
                new() { Ecosystem = DependencyEcosystem.Nuget, Kind = DependencyCoverageGap.ManifestsWithoutLockfile, Files = 4, Repositories = 1 }]
        });
        Assert.Contains("dependencies: partial\nmay hide uses: npm 1 files not parsed; nuget 4 manifests without lockfile\n",
            Assert.IsType<ToolOutput>(await partial.CallAsync("list_dependencies", """{"repository":"api"}""")).Render(null));
    }

    // A repository's rows by name: a line per package version and kind of use with its use count and findings, and a line per file with
    // the uses' locations and contexts. Each file is one item, cited before its path.
    [Fact]
    public async Task List_dependencies_renders_each_package_with_its_files_and_cites_each_file_once()
    {
        var gateway = Resolving(RepositoryPermissions.DependenciesRead).On<ListRepositoryDependenciesRequest, ListRepositoryDependenciesResponse>(_ => new()
        {
            State = DependencyCoverageState.Scanned, SecurityState = RepositorySecurityState.Scanned, Commit = Commit, CodeReadable = true, NextCursor = "next",
            Rows =
            [
                Row("actions/checkout", "v4", [File(".github/workflows/ci.yml", ("12", ["build"]), ("30", ["lint"])), File(".github/workflows/release.yml", ("18", ["publish"]))],
                    PackageOrigin.Action, DependencyDirectness.Direct, ecosystem: DependencyEcosystem.GithubActions),
                Row("mcr.microsoft.com/dotnet/sdk", "9.0", [File("Dockerfile", ("1", ["build"])) with { DeclaredReason = DeclaredReason.NoLockfileFormat }],
                    PackageOrigin.Declared, DependencyDirectness.Direct,
                    ecosystem: DependencyEcosystem.Docker),
                Row("lodash", "4.17.20", [File("package-lock.json", ("node_modules/lodash", []), ("node_modules/a/node_modules/lodash", []))],
                    security: new() { Check = AdvisoryCheck.Checked, OpenFindings = 2, UncertainFindings = 0, Severity = SecuritySeverity.High }),
                Row("react", "^18.2.0", [File("package.json", (null, [])) with { DeclaredReason = DeclaredReason.NotMatchedToLockfile }], PackageOrigin.Declared,
                    DependencyDirectness.Direct, DependencyKind.Runtime,
                    new() { Check = AdvisoryCheck.DeclaredRange, OpenFindings = 0, UncertainFindings = 0 }),
                Row("vite", "^5.0.0", [File("package.json", (null, [])) with { DeclaredReason = DeclaredReason.NotMatchedToLockfile }], PackageOrigin.Declared,
                    DependencyDirectness.Direct, DependencyKind.Runtime,
                    new() { Check = AdvisoryCheck.Checked, OpenFindings = 0, UncertainFindings = 0, PartialOverlaps = 1 }),
                Row("System.Text.Json", "8.0.4", [File("src/App/packages.lock.json", (null, ["net8.0"]))], ecosystem: DependencyEcosystem.Nuget,
                    security: new() { Check = AdvisoryCheck.Checked, OpenFindings = 0, UncertainFindings = 0 })
            ]
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("list_dependencies", """{"repository":"api","query":"o","limit":3}"""));
        var request = gateway.Last<ListRepositoryDependenciesRequest>();
        Assert.Equal((7L, "o", 3), (request.RepositoryId, request.Query, request.Limit));
        Assert.Equal("api", gateway.Last<ResolveRepositoriesRequest>().Addresses.OfType<RepositoryNameSelector>().Single().Name);
        Assert.Equal([".github/workflows/ci.yml", ".github/workflows/release.yml", "Dockerfile", "package-lock.json", "package.json", "src/App/packages.lock.json"],
            output.Items.Select(x => x.Path!));
        Assert.All(output.Items, x => Assert.Equal((ToolItemKind.Source, 7L, Commit), (x.Kind, x.RepositoryId!.Value, x.Revision!)));
        Assert.Equal("""
            ## example.test/acme/api revision 0123456789ab
            dependencies: scanned, security: scanned
            github-actions/actions/checkout action v4 direct 3 uses in 2 files
              .github/workflows/ci.yml at 12, 30 in jobs build, lint
              .github/workflows/release.yml at 18 in job publish
            docker/mcr.microsoft.com/dotnet/sdk declared 9.0 direct
              Dockerfile at 1 in stage build
            npm/lodash 4.17.20 transitive 2 uses 2 open high
              package-lock.json at node_modules/lodash, node_modules/a/node_modules/lodash
            npm/react declared ^18.2.0 direct runtime not checked: a range no lockfile resolves
              package.json (not matched to a lockfile)
            npm/vite declared ^5.0.0 direct runtime range allows affected versions
              package.json (not matched to a lockfile)
            nuget/System.Text.Json 8.0.4 transitive
              src/App/packages.lock.json only in net8.0
            continuation: next

            """.Replace("\r\n", "\n"), output.Render(null));
        Assert.Contains("github-actions/actions/checkout action v4 direct 3 uses in 2 files\n  [c1] .github/workflows/ci.yml at 12, 30 in jobs build, lint\n"
            + "  [c2] .github/workflows/release.yml at 18 in job publish\n", output.Render(["c1", "c2", "c3", "c4", "c5", "c6"]));
        var record = ScriptJson.Of(output);
        Assert.Contains("\"path\": \"package.json\",\n          \"declared\": \"not matched to lockfile\"", record.ReplaceLineEndings("\n"));
        Assert.Contains("""
            {
              "package": "github-actions/actions/checkout",
              "version": "v4",
              "origin": "action",
              "directness": "direct",
              "files": [
                {
                  "ref": "r0",
                  "path": ".github/workflows/ci.yml",
                  "uses": [
                    {
                      "location": "12",
                      "contexts": [
                        "build"
                      ]
                    },
                    {
                      "location": "30",
                      "contexts": [
                        "lint"
                      ]
                    }
                  ]
                },
                {
                  "ref": "r1",
        """, record);
        Assert.Contains("""
              "security": {
                "check": "checked",
                "open": 2,
                "uncertain": 0,
                "severity": "high"
              },
              "files": [
                {
                  "ref": "r3",
                  "path": "package-lock.json",
        """, record);
        Assert.Contains("""
              "security": {
                "check": "checked",
                "open": 0,
                "uncertain": 0,
                "partialOverlaps": 1
              },
        """, record);
    }

    [Fact]
    public async Task A_name_that_resolves_to_no_repository_is_unresolved()
    {
        var gateway = new FakeGateway().On<ResolveRepositoriesRequest, ResolveRepositoriesResponse>(_ =>
            throw new OperationFailure(FailureCode.RepositoryNotFound, "none") { Candidates = ["example.test/acme/api"] });
        var result = Assert.IsType<ToolUnresolved>(await gateway.CallAsync("list_dependencies", """{"repository":"apx"}"""));
        Assert.Equal(("apx", false), (result.Name, result.Ambiguous));
        Assert.Equal(["example.test/acme/api"], result.Candidates);
    }

    private static FakeGateway Packages(params PackageSuggestion[] suggestions) => new FakeGateway()
        .On<CompletePackagesRequest, CompletePackagesResponse>(_ => new() { Suggestions = suggestions, HasMore = false, Coverage = Covered(5) });

    private static DependencyCoverage Covered(long analysed, params DependencyStateCount[] notAnalysed) =>
        new() { Analysed = analysed, NotAnalysed = notAnalysed, Gaps = [], TransitiveNotRecorded = [] };

    private static PackageSuggestion Suggestion(DependencyEcosystem ecosystem, string name) =>
        new() { Ecosystem = ecosystem, CanonicalName = name, DisplayName = name, Insertion = $"{PackageNames.Token(ecosystem)}/{name}" };

    // One exact name in one ecosystem is the package: its versions, then a row per repository and version with its files, their uses'
    // locations and contexts and their open and uncertain findings counted, then the continuation of the rows. Each distinct file is one item.
    [Fact]
    public async Task Find_package_returns_the_versions_and_the_repositories_using_one_exact_package_by_file()
    {
        var gateway = Packages(Suggestion(DependencyEcosystem.Npm, "lodash"), Suggestion(DependencyEcosystem.Npm, "lodash.merge"))
            .On<GetPackageUsageRequest, GetPackageUsageResponse>(_ => new()
            {
                CanonicalName = "lodash", Coverage = Covered(5), AdvisoriesSupported = true, Revision = "rev", UsingRepositories = 2,
                SecurityReadableRepositories = 2, DeclaredOnlyRepositories = 0,
                Versions =
                [
                    new() { Origin = PackageOrigin.Installed, Text = "4.17.20", Subject = "4.17.20", Repositories = 2, Direct = 1, Transitive = 1, Unknown = 0, Instances = 2, SourceKinds = [] },
                    new() { Origin = PackageOrigin.Declared, Text = "^4.0.0", Subject = "^4.0.0", Repositories = 1, Direct = 1, Transitive = 0, Unknown = 0, Instances = 1, SourceKinds = [] }
                ]
            })
            .On<ListPackageRepositoriesRequest, ListPackageRepositoriesResponse>(_ => new()
            {
                Total = 3, Revision = "rev", NextCursor = "cursor",
                Rows =
                [
                    new()
                    {
                        RepositoryId = 7, RepositoryName = Repository, BuildId = Guid.NewGuid(), Commit = Commit, Origin = PackageOrigin.Installed, Text = "4.17.20",
                        Directness = DependencyDirectness.Transitive,
                        Files =
                        [
                            new()
                            {
                                Path = "apps/web/package-lock.json", Kind = DependencyFileKind.Lockfile,
                                Uses = [new() { Location = "node_modules/lodash", Ordinal = 4, Contexts = ["production"] }], Findings = []
                            },
                            new()
                            {
                                Path = "package-lock.json", Kind = DependencyFileKind.Lockfile,
                                Uses = [new() { Location = "node_modules/a/node_modules/lodash", Ordinal = 1, Contexts = [] },
                                    new() { Location = "node_modules/b/node_modules/lodash", Ordinal = 2, Contexts = [] }],
                                Findings =
                                [
                                    new() { FindingId = 12, State = SecurityFindingState.Open, AdvisoryId = "GHSA-aaaa-bbbb-cccc", Severity = SecuritySeverity.Medium },
                                    new() { FindingId = 13, State = SecurityFindingState.Open, AdvisoryId = "GHSA-dddd-eeee-ffff", Severity = SecuritySeverity.High },
                                    new() { FindingId = 14, State = SecurityFindingState.Uncertain, AdvisoryId = "GHSA-gggg-hhhh-iiii", Severity = SecuritySeverity.Low },
                                    new() { FindingId = 15, State = SecurityFindingState.Dismissed, AdvisoryId = "GHSA-jjjj-kkkk-llll", Severity = SecuritySeverity.Critical }
                                ]
                            }
                        ]
                    },
                    new()
                    {
                        RepositoryId = 8, RepositoryName = "example.test/acme/web", BuildId = Guid.NewGuid(), Commit = Commit, Origin = PackageOrigin.Installed,
                        Text = "4.17.20", Directness = DependencyDirectness.Direct, Kind = DependencyKind.Dev,
                        Files = [new() { Path = "package-lock.json", Kind = DependencyFileKind.Lockfile, Uses = [new() { Location = "node_modules/lodash", Ordinal = 0, Contexts = [] }], Findings = [] }]
                    }
                ]
            });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("find_package", """{"package":"lodash","version":"4.17.20"}"""));
        Assert.Equal((DependencyEcosystem.Npm, "lodash"), (gateway.Last<GetPackageUsageRequest>().Ecosystem, gateway.Last<GetPackageUsageRequest>().Name));
        var files = gateway.Last<ListPackageRepositoriesRequest>();
        Assert.Equal((PackageOrigin.Installed, "4.17.20", "rev", null), (files.Origin, files.Text, files.Revision, files.Cursor));
        var text = output.Render(null);
        Assert.StartsWith("""
            ## npm/lodash
            used by 2 repositories
            analysed: 5 of 5 repositories
            4.17.20 in 2 repositories (1 direct, 1 transitive)
            ^4.0.0 declared in 1 repository (1 direct)
            rows: 3
            example.test/acme/api 4.17.20 transitive 3 uses in 2 files
              apps/web/package-lock.json at node_modules/lodash only in production
              package-lock.json at node_modules/a/node_modules/lodash, node_modules/b/node_modules/lodash 2 open 1 uncertain high
            example.test/acme/web 4.17.20 direct dev
              package-lock.json at node_modules/lodash
            continuation: cursor
            """.Replace("\r\n", "\n"), text);
        Assert.Equal([(Repository, "apps/web/package-lock.json"), (Repository, "package-lock.json"), ("example.test/acme/web", "package-lock.json")],
            output.Items.Select(x => (x.Repository!, x.Path!)));
        Assert.All(output.Items, x => Assert.Equal((ToolItemKind.Source, Commit), (x.Kind, x.Revision)));
        Assert.Equal("""
            [
              {
                "repository": "example.test/acme/api",
                "version": "4.17.20",
                "origin": "installed",
                "directness": "transitive",
                "files": [
                  {
                    "ref": "r0",
                    "path": "apps/web/package-lock.json",
                    "uses": [
                      {
                        "location": "node_modules/lodash",
                        "contexts": [
                          "production"
                        ]
                      }
                    ],
                    "findings": []
                  },
                  {
                    "ref": "r1",
                    "path": "package-lock.json",
                    "uses": [
                      {
                        "location": "node_modules/a/node_modules/lodash",
                        "contexts": []
                      },
                      {
                        "location": "node_modules/b/node_modules/lodash",
                        "contexts": []
                      }
                    ],
                    "findings": [
                      {
                        "advisory": "GHSA-aaaa-bbbb-cccc",
                        "state": "open",
                        "severity": "medium",
                        "finding": 12
                      },
                      {
                        "advisory": "GHSA-dddd-eeee-ffff",
                        "state": "open",
                        "severity": "high",
                        "finding": 13
                      },
                      {
                        "advisory": "GHSA-gggg-hhhh-iiii",
                        "state": "uncertain",
                        "severity": "low",
                        "finding": 14
                      },
                      {
                        "advisory": "GHSA-jjjj-kkkk-llll",
                        "state": "dismissed",
                        "severity": "critical",
                        "finding": 15
                      }
                    ]
                  }
                ],
                "moreFiles": 0,
                "moreFindings": []
              },
              {
                "repository": "example.test/acme/web",
                "version": "4.17.20",
                "origin": "installed",
                "directness": "direct",
                "kind": "dev",
                "files": [
                  {
                    "ref": "r2",
                    "path": "package-lock.json",
                    "uses": [
                      {
                        "location": "node_modules/lodash",
                        "contexts": []
                      }
                    ],
                    "findings": []
                  }
                ],
                "moreFiles": 0,
                "moreFindings": []
              }
            ]
            """, System.Text.Json.Nodes.JsonNode.Parse(ScriptJson.Of(output))!["rows"]!.ToJsonString(new() { WriteIndented = true }).ReplaceLineEndings("\n"));

        // A continued page repeats the arguments with the continuation and shows only the rows.
        var next = Assert.IsType<ToolOutput>(await gateway.CallAsync("find_package", """{"package":"lodash","version":"4.17.20","continuation":"cursor"}"""));
        var continued = gateway.Last<ListPackageRepositoriesRequest>();
        Assert.Equal((DependencyEcosystem.Npm, "lodash", PackageOrigin.Installed, "4.17.20", "cursor"),
            (continued.Ecosystem, continued.Name, continued.Origin, continued.Text, continued.Cursor));
        Assert.StartsWith("## npm/lodash\nrows: 3\nexample.test/acme/api", next.Render(null));

        // Without a version, a continued page reads no usage.
        var usages = gateway.Received.Count(x => x is GetPackageUsageRequest);
        await gateway.CallAsync("find_package", """{"package":"npm/lodash","continuation":"cursor"}""");
        Assert.Equal(usages, gateway.Received.Count(x => x is GetPackageUsageRequest));
        continued = gateway.Last<ListPackageRepositoriesRequest>();
        Assert.Equal(((PackageOrigin?)null, (string?)null, (string?)null, "cursor"), (continued.Origin, continued.Text, continued.Revision, continued.Cursor));
    }

    // A declared range that some advisories affect in part reads so in the text, and its file record counts those advisories.
    [Fact]
    public async Task Find_package_marks_a_declared_range_that_allows_affected_versions()
    {
        var gateway = Packages(Suggestion(DependencyEcosystem.Npm, "postcss"))
            .On<ListPackageRepositoriesRequest, ListPackageRepositoriesResponse>(_ => new()
            {
                Total = 1, Revision = "rev",
                Rows =
                [
                    new()
                    {
                        RepositoryId = 7, RepositoryName = Repository, BuildId = Guid.NewGuid(), Commit = Commit, Origin = PackageOrigin.Declared, Text = "^8.3.7",
                        Directness = DependencyDirectness.Direct,
                        Files =
                        [
                            new()
                            {
                                Path = "package.json", Kind = DependencyFileKind.Manifest, DeclaredReason = DeclaredReason.NoLockfile,
                                Uses = [new() { Location = "12", Ordinal = 0, Contexts = [] }], Findings = [], PartialOverlaps = 2
                            }
                        ]
                    }
                ]
            });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("find_package", """{"package":"npm/postcss","continuation":"cursor"}"""));
        Assert.EndsWith(" range allows affected versions\n", output.Render(null));
        var file = System.Text.Json.Nodes.JsonNode.Parse(ScriptJson.Of(output))!["rows"]![0]!["files"]![0]!;
        Assert.Equal(2L, (long)file["partialOverlaps"]!);
    }

    // The same name in two ecosystems, or a prefix, returns the names to choose from.
    [Fact]
    public async Task Find_package_lists_names_when_no_single_package_matches()
    {
        var gateway = Packages(Suggestion(DependencyEcosystem.Npm, "debug"), Suggestion(DependencyEcosystem.Pypi, "debug"));
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("find_package", """{"package":"debug"}"""));
        Assert.Equal("npm/debug\npypi/debug\n", output.Render(null));
        Assert.Equal("""
            {
              "versions": [],
              "rows": [],
              "names": [
                {
                  "package": "npm/debug",
                  "name": "debug"
                },
                {
                  "package": "pypi/debug",
                  "name": "debug"
                }
              ],
              "moreNames": false,
              "packages": []
            }
            """, ScriptJson.Of(output));
        Assert.Empty(output.Items);
    }

    // A package no analysed repository records is answered with the coverage that limits the answer, not as unused: the repositories
    // not analysed by state, the gaps that can hide a use and the similar names.
    [Fact]
    public async Task Find_package_answers_a_package_without_a_recorded_use_with_its_coverage()
    {
        var gateway = Packages(Suggestion(DependencyEcosystem.Nuget, "npgsql.entityframeworkcore.postgresql"))
            .On<GetPackageUsageRequest, GetPackageUsageResponse>(_ => new()
            {
                CanonicalName = "npgsql", AdvisoriesSupported = true, Revision = "rev", UsingRepositories = 0, SecurityReadableRepositories = 0,
                DeclaredOnlyRepositories = 0, Versions = [],
                Coverage = Covered(4, new DependencyStateCount { State = DependencyCoverageState.Failed, Repositories = 23 }) with
                {
                    Gaps = [new() { Ecosystem = DependencyEcosystem.Nuget, Kind = DependencyCoverageGap.FilesNotParsed, Files = 2, Repositories = 1 },
                        new() { Ecosystem = DependencyEcosystem.Nuget, Kind = DependencyCoverageGap.ManifestsWithoutLockfile, Files = 6, Repositories = 3 }]
                }
            });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("find_package", """{"package":"nuget/Npgsql"}"""));
        Assert.Equal("""
            ## nuget/npgsql
            no recorded use in the analysed repositories
            analysed: 4 of 27 repositories
            not analysed: 23 failed
            may hide uses: nuget 2 files not parsed in 1 repository, 6 manifests without lockfile in 3 repositories
            similar names: nuget/npgsql.entityframeworkcore.postgresql

            """.Replace("\r\n", "\n"), output.Render(null));
        var record = System.Text.Json.Nodes.JsonNode.Parse(ScriptJson.Of(output))!;
        Assert.Equal((4L, 27L, "failed", 23L), ((long)record["coverage"]!["analysed"]!, (long)record["coverage"]!["repositories"]!,
            (string)record["coverage"]!["notAnalysed"]![0]!["state"]!, (long)record["coverage"]!["notAnalysed"]![0]!["repositories"]!));
        Assert.Equal("manifests without lockfile", (string?)record["coverage"]!["gaps"]![1]!["gap"]);
    }

    // A name that matches no package says so with the coverage of the names.
    [Fact]
    public async Task Find_package_states_the_coverage_when_no_name_matches()
    {
        var gateway = new FakeGateway().On<CompletePackagesRequest, CompletePackagesResponse>(_ => new()
        {
            Suggestions = [], HasMore = false,
            Coverage = Covered(4, new DependencyStateCount { State = DependencyCoverageState.Failed, Repositories = 23 }) with { TransitiveNotRecorded = [DependencyEcosystem.Maven] }
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("find_package", """{"package":"npgsql"}"""));
        Assert.Equal("no package name matches in the analysed repositories\nanalysed: 4 of 27 repositories\nnot analysed: 23 failed\n"
            + "transitive uses not recorded: maven has no lockfile\n", output.Render(null));
    }

    // A row shows its first three files; one line counts the rest with their open and uncertain findings, and a closing line names
    // list_dependencies. Only the shown files are items.
    [Fact]
    public async Task Find_package_shows_the_first_files_of_a_row_and_counts_the_rest()
    {
        static PackageRepositoryFile Workflow(string name, params PackageRowFinding[] findings) => new()
        {
            Path = $".github/workflows/{name}.yml", Kind = DependencyFileKind.Manifest, Uses = [new() { Location = "9", Ordinal = 0, Contexts = ["build"] }],
            Findings = findings
        };
        static PackageRowFinding Finding(long id, SecurityFindingState state) =>
            new() { FindingId = id, State = state, AdvisoryId = $"GHSA-{id}", Severity = SecuritySeverity.High };
        var gateway = Packages().On<ListPackageRepositoriesRequest, ListPackageRepositoriesResponse>(_ => new()
        {
            Total = 2, Revision = "rev",
            Rows =
            [
                new()
                {
                    RepositoryId = 7, RepositoryName = Repository, BuildId = Guid.NewGuid(), Commit = Commit, Origin = PackageOrigin.Action, Text = "v4",
                    Directness = DependencyDirectness.Direct,
                    Files = [Workflow("a"), Workflow("b"), Workflow("c"), Workflow("d", Finding(1, SecurityFindingState.Open), Finding(2, SecurityFindingState.Dismissed)),
                        Workflow("e", Finding(3, SecurityFindingState.Uncertain))]
                },
                new()
                {
                    RepositoryId = 8, RepositoryName = "example.test/acme/web", BuildId = Guid.NewGuid(), Commit = Commit, Origin = PackageOrigin.Action,
                    Text = "v4", Directness = DependencyDirectness.Direct, Files = [Workflow("a"), Workflow("b"), Workflow("c"), Workflow("d")]
                }
            ]
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("find_package", """{"package":"github-actions/actions/checkout","continuation":"cursor"}"""));
        Assert.Equal("""
            ## github-actions/actions/checkout
            rows: 2
            example.test/acme/api action v4 direct 5 uses in 5 files
              .github/workflows/a.yml at 9 in job build
              .github/workflows/b.yml at 9 in job build
              .github/workflows/c.yml at 9 in job build
              … 2 more files 1 open 1 uncertain high
            example.test/acme/web action v4 direct 4 uses in 4 files
              .github/workflows/a.yml at 9 in job build
              .github/workflows/b.yml at 9 in job build
              .github/workflows/c.yml at 9 in job build
              … 1 more file
            list_dependencies with a repository and query actions/checkout lists all its files

            """.Replace("\r\n", "\n"), output.Render(null));
        Assert.Equal(6, output.Items.Count);
        Assert.DoesNotContain(output.Items, x => x.Path == ".github/workflows/d.yml");
        // The record shows the same files and gives the rest as a count with their findings.
        var rows = System.Text.Json.Nodes.JsonNode.Parse(ScriptJson.Of(output))!["rows"]!.AsArray();
        Assert.Equal([3, 3], rows.Select(x => x!["files"]!.AsArray().Count));
        Assert.Equal([2, 1], rows.Select(x => (int)x!["moreFiles"]!));
        Assert.Equal([1, 2, 3], rows[0]!["moreFindings"]!.AsArray().Select(x => (long)x!["finding"]!));
        Assert.Empty(rows[1]!["moreFindings"]!.AsArray());
    }

    // A declared use names what its declaration states beyond the constraint as written: the version another file supplies and the
    // condition it applies under.
    [Fact]
    public async Task Find_package_names_the_specification_of_a_declared_use()
    {
        var gateway = Packages().On<ListPackageRepositoriesRequest, ListPackageRepositoriesResponse>(_ => new()
        {
            Total = 1, Revision = "rev",
            Rows =
            [
                new()
                {
                    RepositoryId = 7, RepositoryName = Repository, BuildId = Guid.NewGuid(), Commit = Commit, Origin = PackageOrigin.Declared, Text = "13.0.1",
                    Directness = DependencyDirectness.Direct,
                    Files =
                    [
                        new()
                        {
                            Path = "src/App/App.csproj", Kind = DependencyFileKind.Manifest, Findings = [],
                            Uses = [new()
                            {
                                Location = "12", Ordinal = 0, Contexts = [], Specification = new()
                                {
                                    Strength = DependencyStrength.Strict, Version = "13.0.1",
                                    Supplied = new() { Value = "13.0.1", Path = "Directory.Packages.props" },
                                    Condition = "'$(Configuration)' == 'Debug'"
                                }
                            }]
                        }
                    ]
                }
            ]
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("find_package", """{"package":"nuget/Newtonsoft.Json","continuation":"cursor"}"""));
        Assert.Equal("""
            ## nuget/Newtonsoft.Json
            rows: 1
            example.test/acme/api declared 13.0.1 direct
              src/App/App.csproj at 12 (version 13.0.1 from Directory.Packages.props, condition '$(Configuration)' == 'Debug')

            """.Replace("\r\n", "\n"), output.Render(null));
        Assert.Equal("version 13.0.1 from Directory.Packages.props, condition '$(Configuration)' == 'Debug'",
            (string?)System.Text.Json.Nodes.JsonNode.Parse(ScriptJson.Of(output))!["rows"]![0]!["files"]![0]!["uses"]![0]!["specification"]);
    }

    // A version without a recorded use answers with the recorded versions, the repositories not analysed and no rows.
    [Fact]
    public async Task A_version_without_a_recorded_use_answers_with_the_recorded_versions()
    {
        var gateway = Packages().On<GetPackageUsageRequest, GetPackageUsageResponse>(_ => new()
        {
            CanonicalName = "lodash", AdvisoriesSupported = true, Revision = "rev", UsingRepositories = 1, SecurityReadableRepositories = 0,
            DeclaredOnlyRepositories = 1,
            Coverage = Covered(3, new() { State = DependencyCoverageState.Failed, Repositories = 2 }, new() { State = DependencyCoverageState.Pending, Repositories = 0 }),
            Versions = [new() { Origin = PackageOrigin.Installed, Text = "4.17.20", Subject = "4.17.20", Repositories = 1, Direct = 1, Transitive = 0, Unknown = 0, Instances = 1, SourceKinds = [] }]
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("find_package", """{"package":"npm/lodash","version":"1.0.0"}"""));
        Assert.Equal(0, output.ResultCount);
        var text = output.Render(null);
        Assert.Contains("used by 1 repository\nanalysed: 3 of 5 repositories\nnot analysed: 2 failed\n4.17.20 in 1 repository (1 direct)\n", text);
        Assert.Contains("version 1.0.0: no recorded use in the analysed repositories; 1 repository declares the package without an installed version\n", text);
        Assert.Contains("rows: 0", text);
        Assert.DoesNotContain(gateway.Received, x => x is ListPackageRepositoriesRequest or CompletePackagesRequest);
    }

    // An ecosystem alone, written ecosystem/ or ecosystem/*, lists the ecosystem's packages a page at a time from the package directory: each
    // with its repository and version counts, its newest versions and its open and uncertain findings. A declared empty constraint is any
    // version. A bare ecosystem token stays a package name.
    [Theory]
    [InlineData("terraform/")]
    [InlineData("Terraform/*")]
    public async Task Find_package_lists_the_packages_of_an_ecosystem_given_alone(string package)
    {
        var gateway = new FakeGateway().On<ListPackageDirectoryRequest, ListPackageDirectoryResponse>(_ => new()
        {
            Total = 3, Coverage = Covered(480), NextCursor = "next",
            Rows =
            [
                new()
                {
                    Ecosystem = DependencyEcosystem.Terraform, CanonicalName = "registry.terraform.io/hashicorp/aws", Name = "registry.terraform.io/hashicorp/aws",
                    Repositories = 5, Versions = 10, Newest = ["5.39.1", "5.22.0", "4.15.1"], OpenFindings = 2, UncertainFindings = 1,
                    Severity = SecuritySeverity.High
                },
                new()
                {
                    Ecosystem = DependencyEcosystem.Terraform, CanonicalName = "terraform-aws-modules/vpc/aws", Name = "terraform-aws-modules/vpc/aws",
                    Repositories = 2, Versions = 2, Newest = ["~> 5.0", "5.5.3"], OpenFindings = 0, UncertainFindings = 0
                },
                new()
                {
                    Ecosystem = DependencyEcosystem.Terraform, CanonicalName = "terraform-aws-modules/rds-aurora/aws", Name = "terraform-aws-modules/rds-aurora/aws",
                    Repositories = 1, Versions = 1, Newest = [""]
                }
            ]
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("find_package", $$"""{"package":"{{package}}","limit":3,"continuation":"cursor"}"""));
        var request = gateway.Last<ListPackageDirectoryRequest>();
        Assert.Equal((DependencyEcosystem.Terraform, (string?)null, false, "cursor", 3),
            (request.Ecosystem!.Value, request.Query, request.Findings, request.Cursor, request.Limit));
        Assert.Equal(3, output.ResultCount);
        Assert.Empty(output.Items);
        Assert.Equal("""
            ## terraform packages
            packages: 3
            analysed: 480 of 480 repositories
            terraform/registry.terraform.io/hashicorp/aws in 5 repositories, 10 versions: 5.39.1, 5.22.0, 4.15.1 … 2 open 1 uncertain high
            terraform/terraform-aws-modules/vpc/aws in 2 repositories, 2 versions: ~> 5.0, 5.5.3
            terraform/terraform-aws-modules/rds-aurora/aws in 1 repository, 1 version: any version
            continuation: next

            """.Replace("\r\n", "\n"), output.Render(null));
        var record = System.Text.Json.Nodes.JsonNode.Parse(ScriptJson.Of(output))!;
        Assert.Equal((3L, 480L, "next"), ((long)record["total"]!, (long)record["coverage"]!["analysed"]!, (string)record["continuation"]!));
        Assert.Equal("""
            {
              "package": "terraform/registry.terraform.io/hashicorp/aws",
              "name": "registry.terraform.io/hashicorp/aws",
              "repositories": 5,
              "versions": 10,
              "newest": [
                "5.39.1",
                "5.22.0",
                "4.15.1"
              ],
              "open": 2,
              "uncertain": 1,
              "severity": "high"
            }
            """.Replace("\r\n", "\n"), record["packages"]![0]!.ToJsonString(new() { WriteIndented = true }).Replace("\r\n", "\n"));
        Assert.DoesNotContain(gateway.Received, x => x is CompletePackagesRequest or GetPackageUsageRequest);
    }

    [Fact]
    public async Task Find_package_with_an_ecosystem_alone_takes_no_version()
    {
        var failure = await Assert.ThrowsAsync<OperationFailure>(() => new FakeGateway().CallAsync("find_package", """{"package":"npm/","version":"1.0.0"}"""));
        Assert.Equal(FailureCode.InvalidArgument, failure.Code);
    }

    // A name the completion marks exact in its ecosystem's canonical form is the package, though written differently: Terraform's
    // hashicorp/aws is registry.terraform.io/hashicorp/aws.
    [Fact]
    public async Task Find_package_takes_the_name_the_completion_marks_exact()
    {
        var gateway = Packages(Suggestion(DependencyEcosystem.Terraform, "registry.terraform.io/hashicorp/aws") with { Exact = true },
                Suggestion(DependencyEcosystem.Npm, "hashicorp/aws-tools"))
            .On<GetPackageUsageRequest, GetPackageUsageResponse>(_ => new()
            {
                CanonicalName = "registry.terraform.io/hashicorp/aws", Coverage = Covered(1), AdvisoriesSupported = false, Revision = "rev", UsingRepositories = 1,
                SecurityReadableRepositories = 0, DeclaredOnlyRepositories = 0,
                Versions = [new() { Origin = PackageOrigin.Installed, Text = "5.39.1", Subject = "5.39.1", Repositories = 1, Direct = 1, Transitive = 0, Unknown = 0, Instances = 1, SourceKinds = [] }]
            })
            .On<ListPackageRepositoriesRequest, ListPackageRepositoriesResponse>(_ => new() { Total = 0, Revision = "rev", Rows = [] });
        Assert.IsType<ToolOutput>(await gateway.CallAsync("find_package", """{"package":"hashicorp/aws"}"""));
        var usage = gateway.Last<GetPackageUsageRequest>();
        Assert.Equal((DependencyEcosystem.Terraform, "registry.terraform.io/hashicorp/aws"), (usage.Ecosystem, usage.Name));
    }
}
