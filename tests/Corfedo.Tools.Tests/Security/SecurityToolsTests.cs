using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Tools.Records;
using Corfedo.Tools.Tests.Records;

namespace Corfedo.Tools.Tests.Security;

/// <summary>The security tools: filters, record lines with indented titles, and finding and advisory items.</summary>
[Trait("Category", "Unit")]
public sealed class SecurityToolsTests
{
    private const string Repository = "example.test/acme/api", Commit = "0123456789abcdef0123456789abcdef01234567";

    private static SecurityAdvisoryHeading Heading(string id, string? title, SecuritySeverity severity = SecuritySeverity.Critical,
        SecurityClassification classification = SecurityClassification.Vulnerability) =>
        new() { GroupId = 1, AdvisoryId = id, Title = title, Severity = severity, Classification = classification };

    private static SecurityFindingRow Finding(long id, string advisory, string? title, bool? direct = false, IReadOnlyList<string>? fixedVersions = null,
        SecurityFindingOrigin origin = SecurityFindingOrigin.Installed) => new()
    {
        FindingId = id, RepositoryId = 7, RepositoryName = Repository, Advisory = Heading(advisory, title), Ecosystem = DependencyEcosystem.Pypi,
        PackageName = "certifi", Origin = origin, Subject = "2026.10.18", ManifestPath = "uv.lock", IsDirect = direct, Severity = SecuritySeverity.Critical,
        FixedVersions = fixedVersions ?? ["2026.10.19"], State = SecurityFindingState.Open, FirstDetectedAt = new(2026, 10, 26, 16, 50, 0, TimeSpan.Zero), Revision = 1
    };

    // Unresolved findings by default, with the package filter's ecosystem and name; one line per finding with its title under it.
    [Fact]
    public async Task Findings_render_one_line_each_with_the_title_indented()
    {
        var gateway = new FakeGateway().On<ListSecurityFindingsRequest, ListSecurityFindingsResponse>(_ => new()
        {
            NextCursor = "more", Total = 1234, TotalCapped = false,
            Findings = [Finding(193, "GHSA-6q48-6c7w-9gw2", "certifi bundles emSign root CAs"), Finding(97, "CVE-2019-10744", null, null, [],
                SecurityFindingOrigin.Declared)]
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("list_security_findings",
            """{"package":"pypi/certifi","severities":["critical","unknown"],"limit":2}"""));
        var request = gateway.Last<ListSecurityFindingsRequest>();
        Assert.Equal([SecurityFindingState.Open, SecurityFindingState.Uncertain], request.Filter.States);
        Assert.Equal([SecuritySeverity.Critical, SecuritySeverity.NotCalculated, SecuritySeverity.Unknown], request.Filter.Severities);
        Assert.Equal((DependencyEcosystem.Pypi, "certifi", 2), (request.Filter.Ecosystem, request.Filter.Package, request.Limit));
        Assert.Equal("""
            matching: 1234 findings
            GHSA-6q48-6c7w-9gw2 critical open example.test/acme/api pypi/certifi 2026.10.18 transitive uv.lock fixed 2026.10.19 finding 193
              certifi bundles emSign root CAs
            CVE-2019-10744 critical open example.test/acme/api pypi/certifi declared 2026.10.18 unknown uv.lock no fix finding 97
            continuation: more

            """.Replace("\r\n", "\n"), output.Render(null));
        Assert.StartsWith("matching: 1234 findings\n[c1] GHSA-6q48", output.Render(["c1", "c2"]));
        Assert.Equal([(ToolItemKind.Finding, 7L, 193L), (ToolItemKind.Finding, 7L, 97L)], output.Items.Select(x => (x.Kind, x.RepositoryId!.Value, x.FindingId!.Value)));
        Assert.Equal("""
            {
              "matching": 1234,
              "matchingCapped": false,
              "findings": [
                {
                  "ref": "r0",
                  "finding": 193,
                  "advisory": "GHSA-6q48-6c7w-9gw2",
                  "severity": "critical",
                  "state": "open",
                  "classification": "vulnerability",
                  "title": "certifi bundles emSign root CAs",
                  "repository": "example.test/acme/api",
                  "package": "pypi/certifi",
                  "origin": "installed",
                  "version": "2026.10.18",
                  "directness": "transitive",
                  "path": "uv.lock",
                  "fixed": [
                    "2026.10.19"
                  ]
                },
                {
                  "ref": "r1",
                  "finding": 97,
                  "advisory": "CVE-2019-10744",
                  "severity": "critical",
                  "state": "open",
                  "classification": "vulnerability",
                  "repository": "example.test/acme/api",
                  "package": "pypi/certifi",
                  "origin": "declared",
                  "version": "2026.10.18",
                  "directness": "unknown",
                  "path": "uv.lock",
                  "fixed": []
                }
              ],
              "continuation": "more"
            }
            """, ScriptJson.Of(output));
    }

    // Findings across repositories start with the repositories by security state, since findings come only from the evaluated ones;
    // a continued page has no states.
    [Fact]
    public async Task Findings_across_repositories_state_the_repositories_by_security_state()
    {
        var gateway = new FakeGateway().On<ListSecurityFindingsRequest, ListSecurityFindingsResponse>(request => new()
        {
            Total = 1, TotalCapped = false, Findings = [Finding(193, "GHSA-6q48-6c7w-9gw2", null)],
            Coverage = request.Cursor is not null ? [] : [new() { State = RepositorySecurityState.Pending, Repositories = 3 },
                new() { State = RepositorySecurityState.Failed, Repositories = 4 }, new() { State = RepositorySecurityState.Scanned, Repositories = 20 }]
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("list_security_findings", "{}"));
        Assert.StartsWith("security: 3 pending, 4 failed, 20 scanned\nmatching: 1 finding", output.Render(null));
        var record = System.Text.Json.Nodes.JsonNode.Parse(ScriptJson.Of(output))!;
        Assert.Equal([("pending", 3L), ("failed", 4L), ("scanned", 20L)],
            record["repositories"]!.AsArray().Select(x => ((string)x!["state"]!, (long)x["repositories"]!)));

        var next = Assert.IsType<ToolOutput>(await gateway.CallAsync("list_security_findings", """{"continuation":"more"}"""));
        Assert.StartsWith("matching: 1 finding", next.Render(null));
        Assert.Null(System.Text.Json.Nodes.JsonNode.Parse(ScriptJson.Of(next))!["repositories"]);
    }

    // A repository filter reads the repository's findings with its coverage and what the coverage did not check, one line per
    // category with each ecosystem's gaps.
    [Fact]
    public async Task A_repository_filter_lists_its_findings_under_its_coverage()
    {
        var gateway = new FakeGateway()
            .On<ResolveRepositoriesRequest, ResolveRepositoriesResponse>(x =>
            {
                Assert.Equal(RepositoryPermissions.SecurityRead, x.Permission);
                return new() { Addresses = [new() { RepositoryId = 7, Name = Repository }] };
            })
            .On<ListRepositorySecurityFindingsRequest, ListRepositorySecurityFindingsResponse>(_ => new()
            {
                Findings = [], Total = 0, TotalCapped = false,
                Coverage = new()
                {
                    State = RepositorySecurityState.Scanned, Partial = true, OpenFindings = 0, UncertainFindings = 0,
                    Details = [new() { Ecosystem = DependencyEcosystem.Npm, Kind = SecurityCoverageKind.EvaluatedSubjects, Count = 12 },
                        new() { Ecosystem = DependencyEcosystem.Nuget, Kind = SecurityCoverageKind.DeclaredRangesNotEvaluated, Count = 86 },
                        new() { Ecosystem = DependencyEcosystem.Nuget, Kind = SecurityCoverageKind.ManifestsWithoutLockfile, Count = 22 },
                        new() { Ecosystem = DependencyEcosystem.Npm, Kind = SecurityCoverageKind.ManifestsWithoutLockfile, Count = 3 },
                        new() { Ecosystem = DependencyEcosystem.Nuget, Kind = SecurityCoverageKind.UnresolvedVersionProperty, Count = 5 },
                        new() { Ecosystem = DependencyEcosystem.Docker, Kind = SecurityCoverageKind.UnsupportedDeclared, Count = 2 }],
                    Freshness = new() { Feeds = [] }
                }
            });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("list_security_findings", """{"repository":"api","states":["dismissed"]}"""));
        Assert.Equal([SecurityFindingState.Dismissed], gateway.Last<ListRepositorySecurityFindingsRequest>().Filter.States);
        Assert.Equal("""
            ## example.test/acme/api
            security: scanned
            not supported: docker 2 unsupported declared
            version not known: nuget 22 manifests without lockfile, 5 unresolved version property; npm 3 manifests without lockfile
            form not checked: nuget 86 declared ranges not evaluated
            no findings

            """.Replace("\r\n", "\n"), output.Render(null));
        var record = Assert.IsType<ListSecurityFindingsResult>(output.Record(["r0"]));
        Assert.Equal([(GapCategory.VersionNotKnown, "nuget", "unresolved version property", 5L), (GapCategory.FormNotChecked, "nuget", "declared ranges not evaluated", 86L)],
            record.Gaps!.Where(x => x.Ecosystem == "nuget").Skip(1).Select(x => (x.Category, x.Ecosystem, x.Gap, x.Count)));
    }

    [Theory]
    [InlineData("""{"package":"certifi"}""", "ecosystem/name")]
    [InlineData("""{"severities":["severe"]}""", "severities")]
    [InlineData("""{"limit":101}""", "limit")]
    public async Task Invalid_filters_fail_with_a_message_the_model_can_correct_from(string arguments, string named)
    {
        var failure = await Assert.ThrowsAsync<OperationFailure>(() => new FakeGateway().CallAsync("list_security_findings", arguments));
        Assert.Equal(FailureCode.InvalidArgument, failure.Code);
        Assert.Contains(named, failure.Message);
    }

    // An uncertain declared version says why: no lockfile records the version the build uses.
    [Fact]
    public async Task An_uncertain_declared_version_says_to_check_the_version_the_build_uses()
    {
        var gateway = new FakeGateway()
            .On<ResolveRepositoriesRequest, ResolveRepositoriesResponse>(_ => new() { Addresses = [new() { RepositoryId = 7, Name = Repository }] })
            .On<GetSecurityFindingRequest, GetSecurityFindingResponse>(x => new()
            {
                Finding = Finding(x.FindingId, "GHSA-6q48-6c7w-9gw2", null, true, null, SecurityFindingOrigin.Declared) with { State = SecurityFindingState.Uncertain },
                MatchKind = SecurityMatchKind.DeclaredVersion, UncertainReason = SecurityUncertainReason.DeclaredVersion,
                FirstDetectedBuildId = Guid.NewGuid(), LastSeenBuildId = Guid.NewGuid(), LastSeenBuildServing = true, LastSeenAt = new(2026, 10, 27, 0, 0, 0, TimeSpan.Zero),
                Matches = [], Instances = [], RelatedFindings = [], CodeReadable = false, CoverageState = RepositorySecurityState.Scanned, EvidenceCommit = Commit,
                Declarations = [new() { Path = "uv.lock", Name = "certifi", Constraint = "2026.10.18", IntroducesTransitive = false, Specification = new() }]
            });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("get_security_finding", """{"repository":"api","finding":12}"""));
        Assert.Contains("""
            match: declared version
            uncertain: Declared version 2026.10.18 is affected. Check the version your build uses.
            fixed: 2026.10.19
            """.Replace("\r\n", "\n"), output.Render(null));
        Assert.Contains("declared: uv.lock certifi 2026.10.18\n", output.Render(null));
    }

    // An uncertain declared range says why: every version it allows is affected, but the declaration is conditional.
    [Fact]
    public async Task An_uncertain_declared_range_says_its_declaration_is_conditional()
    {
        var gateway = new FakeGateway()
            .On<ResolveRepositoriesRequest, ResolveRepositoriesResponse>(_ => new() { Addresses = [new() { RepositoryId = 7, Name = Repository }] })
            .On<GetSecurityFindingRequest, GetSecurityFindingResponse>(x => new()
            {
                Finding = Finding(x.FindingId, "GHSA-6q48-6c7w-9gw2", null, true, null, SecurityFindingOrigin.DeclaredRange) with
                {
                    State = SecurityFindingState.Uncertain, Subject = ">=1.0,<2"
                },
                MatchKind = SecurityMatchKind.DeclaredRange, UncertainReason = SecurityUncertainReason.ConditionalRange,
                FirstDetectedBuildId = Guid.NewGuid(), LastSeenBuildId = Guid.NewGuid(), LastSeenBuildServing = true, LastSeenAt = new(2026, 10, 27, 0, 0, 0, TimeSpan.Zero),
                Matches = [], Instances = [], RelatedFindings = [], CodeReadable = false, CoverageState = RepositorySecurityState.Scanned, EvidenceCommit = Commit,
                Declarations = []
            });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("get_security_finding", """{"repository":"api","finding":12}"""));
        Assert.Contains(" declared range >=1.0,<2 ", output.Render(null));
        Assert.Contains("""
            match: declared range
            uncertain: Every version >=1.0,<2 allows is affected, but the declaration applies only under a condition.
            """.Replace("\r\n", "\n"), output.Render(null));
    }

    // A finding's details, with its manifest at the evidence commit as a second item when the caller may read code.
    [Fact]
    public async Task A_finding_renders_its_match_path_and_related_findings()
    {
        var gateway = new FakeGateway()
            .On<ResolveRepositoriesRequest, ResolveRepositoriesResponse>(_ => new() { Addresses = [new() { RepositoryId = 7, Name = Repository }] })
            .On<GetSecurityFindingRequest, GetSecurityFindingResponse>(x => new()
            {
                Finding = Finding(x.FindingId, "GHSA-6q48-6c7w-9gw2", "certifi bundles emSign root CAs"), MatchKind = SecurityMatchKind.ListedVersion,
                FirstDetectedBuildId = Guid.NewGuid(), LastSeenBuildId = Guid.NewGuid(), LastSeenBuildServing = true, LastSeenAt = new(2026, 10, 27, 0, 0, 0, TimeSpan.Zero),
                Matches =
                [
                    new()
                    {
                        Source = new() { OsvId = "PYSEC-2026-4320", Database = AdvisorySourceDatabase.Pysec, Licence = AdvisorySourceLicence.CcBy40, RecordUrl = "https://osv.dev/x" },
                        AffectedOrdinal = 0, MatchKind = SecurityMatchKind.ListedVersion, FixedVersions = ["2026.10.19"],
                        Ranges = [new() { Kind = AdvisoryRangeKind.Ecosystem, Events = [new() { Kind = AdvisoryRangeEventKind.Introduced, Value = "2019.03.09" },
                            new() { Kind = AdvisoryRangeEventKind.Fixed, Value = "2026.10.19" }] }]
                    }
                ],
                Instances = [new() { Path = "uv.lock", IsDirect = false, Version = "2026.10.18" }],
                Path = new() { Steps = [new() { Name = "httpx", Version = "0.28.1" }, new() { Name = "certifi", Version = "2026.10.18" }], OtherPaths = 0 },
                RelatedFindings = [Finding(176, "GHSA-6q48-6c7w-9gw2", null)], CodeReadable = true, CoverageState = RepositorySecurityState.Scanned,
                EvidenceCommit = Commit,
                Declarations =
                [
                    new()
                    {
                        Path = "pyproject.toml", Name = "httpx", Constraint = "$(HttpxVersion)", IntroducesTransitive = true, Specification = new()
                        {
                            Strength = DependencyStrength.Strict,
                            Supplied = new() { Value = ">=0.28", Path = "requirements/base.toml", Property = "HttpxVersion" }
                        }
                    },
                    new()
                    {
                        Path = "pom.xml", Name = "httpx", Constraint = "", IntroducesTransitive = false, Specification = new()
                        {
                            Strength = DependencyStrength.Minimum, Version = "0.28.1",
                            Supplied = new() { Value = "0.28.1", Path = "Directory.Packages.props" },
                            Condition = "ci"
                        }
                    }
                ]
            });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("get_security_finding", """{"repository":"api","finding":193}"""));
        Assert.Equal((7L, 193L), (gateway.Last<GetSecurityFindingRequest>().RepositoryId, gateway.Last<GetSecurityFindingRequest>().FindingId));
        Assert.Equal("""
            ## example.test/acme/api revision 0123456789ab
            finding 193 GHSA-6q48-6c7w-9gw2 critical open
            title: certifi bundles emSign root CAs
            package: pypi/certifi 2026.10.18 transitive uv.lock
            match: listed version
            affected: PYSEC-2026-4320 introduced 2019.03.09 fixed 2026.10.19
            fixed: 2026.10.19
            instance: uv.lock 2026.10.18 transitive
            path: httpx 0.28.1 > certifi 2026.10.18
            declared via: pyproject.toml httpx $(HttpxVersion) (version >=0.28 from HttpxVersion in requirements/base.toml)
            declared: pom.xml httpx (version 0.28.1 from Directory.Packages.props, condition ci)
            detected: 2026-10-26, last seen 2026-10-27
            related: finding 176 2026.10.18 uv.lock open

            """.Replace("\r\n", "\n"), output.Render(null));
        Assert.Equal([ToolItemKind.Finding, ToolItemKind.Source], output.Items.Select(x => x.Kind));
        Assert.Contains("[c1] finding 193", output.Render(["c1", "c2"]));
        Assert.Contains("transitive [c2] uv.lock\n", output.Render(["c1", "c2"]));
        Assert.Equal("""
            {
              "finding": {
                "ref": "r0",
                "finding": 193,
                "advisory": "GHSA-6q48-6c7w-9gw2",
                "severity": "critical",
                "state": "open",
                "classification": "vulnerability",
                "title": "certifi bundles emSign root CAs",
                "repository": "example.test/acme/api",
                "package": "pypi/certifi",
                "origin": "installed",
                "version": "2026.10.18",
                "directness": "transitive",
                "path": "uv.lock",
                "fixed": [
                  "2026.10.19"
                ]
              },
              "revision": "0123456789ab",
              "fileRef": "r1",
              "match": "listed version",
              "affected": [
                {
                  "ranges": [
                    "introduced 2019.03.09 fixed 2026.10.19"
                  ],
                  "versions": [],
                  "source": "PYSEC-2026-4320"
                }
              ],
              "instances": [
                {
                  "path": "uv.lock",
                  "version": "2026.10.18",
                  "directness": "transitive"
                }
              ],
              "dependencyPath": [
                "httpx 0.28.1",
                "certifi 2026.10.18"
              ],
              "otherPaths": 0,
              "declarations": [
                {
                  "path": "pyproject.toml",
                  "name": "httpx",
                  "constraint": "$(HttpxVersion)",
                  "introducesTransitive": true,
                  "specification": "version >=0.28 from HttpxVersion in requirements/base.toml"
                },
                {
                  "path": "pom.xml",
                  "name": "httpx",
                  "constraint": "",
                  "introducesTransitive": false,
                  "specification": "version 0.28.1 from Directory.Packages.props, condition ci"
                }
              ],
              "detected": "2026-10-26T16:50:00+00:00",
              "lastSeen": "2026-10-27T00:00:00+00:00",
              "related": [
                {
                  "finding": 176,
                  "version": "2026.10.18",
                  "path": "uv.lock",
                  "state": "open"
                }
              ]
            }
            """, ScriptJson.Of(output));
    }

    // Advisories newest first with the title indented; the continuation passes the next page cursor through.
    [Fact]
    public async Task Advisories_render_one_line_each_and_continue_by_group()
    {
        var gateway = new FakeGateway().On<ListSecurityAdvisoriesRequest, ListSecurityAdvisoriesResponse>(_ => new()
        {
            NextCursor = "next-41", Total = 10_000, TotalCapped = true,
            Advisories =
            [
                new()
                {
                    Advisory = Heading("GHSA-6q48-6c7w-9gw2", "certifi bundles emSign root CAs"), Aliases = ["PYSEC-2026-4320"],
                    Published = new(2026, 10, 20, 19, 35, 0, TimeSpan.Zero), AffectedRepositories = 1,
                    PackageEntries = [new() { Source = new() { OsvId = "GHSA-6q48-6c7w-9gw2", Database = AdvisorySourceDatabase.Ghsa, Licence = AdvisorySourceLicence.CcBy40,
                        RecordUrl = "https://osv.dev/x" }, AffectedOrdinal = 0, Ecosystem = DependencyEcosystem.Pypi, Name = "certifi", Ranges = [], Versions = [], FixedVersions = [] }]
                },
                new() { Advisory = Heading("MAL-2026-1", null, SecuritySeverity.Unknown, SecurityClassification.Malware), Aliases = [], AffectedRepositories = 0, PackageEntries = [] }
            ]
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("list_advisories", """{"package":"pypi/certifi","affected":true,"continuation":"page-50"}"""));
        var request = gateway.Last<ListSecurityAdvisoriesRequest>();
        Assert.Equal((DependencyEcosystem.Pypi, "certifi", true, "page-50"), (request.Ecosystem, request.Package, request.AffectedOnly, request.Cursor));
        Assert.Equal("""
            matching: more than 10000 advisories
            GHSA-6q48-6c7w-9gw2 critical vulnerability published 2026-10-20 affects 1 repository pypi/certifi aliases PYSEC-2026-4320
              certifi bundles emSign root CAs
            MAL-2026-1 unknown malware affects 0 repositories
            continuation: next-41

            """.Replace("\r\n", "\n"), output.Render(null));
        Assert.Equal(["GHSA-6q48-6c7w-9gw2", "MAL-2026-1"], output.Items.Select(x => x.Advisory));
        Assert.Equal("""
            {
              "matching": 10000,
              "matchingCapped": true,
              "advisories": [
                {
                  "ref": "r0",
                  "advisory": "GHSA-6q48-6c7w-9gw2",
                  "severity": "critical",
                  "classification": "vulnerability",
                  "title": "certifi bundles emSign root CAs",
                  "published": "2026-10-20T19:35:00+00:00",
                  "affects": 1,
                  "packages": [
                    "pypi/certifi"
                  ],
                  "aliases": [
                    "PYSEC-2026-4320"
                  ]
                },
                {
                  "ref": "r1",
                  "advisory": "MAL-2026-1",
                  "severity": "unknown",
                  "classification": "malware",
                  "affects": 0,
                  "packages": [],
                  "aliases": []
                }
              ],
              "continuation": "next-41"
            }
            """, ScriptJson.Of(output));
    }

    // An advisory with its record details, affected ranges and the findings it causes, each finding cited.
    [Fact]
    public async Task An_advisory_renders_its_records_and_workspace_findings()
    {
        var source = new AdvisoryAttribution { OsvId = "GHSA-6q48-6c7w-9gw2", Database = AdvisorySourceDatabase.Ghsa, Licence = AdvisorySourceLicence.CcBy40, RecordUrl = "https://osv.dev/x" };
        var gateway = new FakeGateway().On<GetSecurityAdvisoryRequest, GetSecurityAdvisoryResponse>(_ => new()
        {
            Advisory = Heading("GHSA-6q48-6c7w-9gw2", "certifi bundles emSign root CAs"), Aliases = ["PYSEC-2026-4320"],
            Members =
            [
                new()
                {
                    Source = source, Summary = "s", Details = "Line one.\r\n\nLine \u001b two.", Published = new(2026, 10, 20, 0, 0, 0, TimeSpan.Zero),
                    Modified = new(2026, 10, 26, 0, 0, 0, TimeSpan.Zero), Active = true, Severity = SecuritySeverity.Critical, Cwes = ["CWE-295"],
                    References = [new() { Type = "Web", Url = "https://example.test/advisory" }], Vectors = [new() { Type = "CVSS_V4", Score = "CVSS:4.0/AV:N" }]
                }
            ],
            AffectedPackages = [new() { Source = source, AffectedOrdinal = 0, Ecosystem = DependencyEcosystem.Pypi, Name = "certifi", Versions = ["1"], FixedVersions = ["2026.10.18"],
                Ranges = [new() { Kind = AdvisoryRangeKind.Ecosystem, Events = [new() { Kind = AdvisoryRangeEventKind.Introduced, Value = "0" }, new() { Kind = AdvisoryRangeEventKind.Fixed, Value = "2026.10.18" }] }] }],
            AffectedInWorkspace = [new() { RepositoryId = 7, Name = Repository, Findings = [Finding(193, "GHSA-6q48-6c7w-9gw2", null)] }], AffectedTruncated = false,
            Weaknesses = [new() { CweId = "CWE-295", Name = "Improper Certificate Validation" }],
            Coverage = [new() { State = RepositorySecurityState.Pending, Repositories = 3 }, new() { State = RepositorySecurityState.Scanned, Repositories = 20 }]
        });
        var output = Assert.IsType<ToolOutput>(await gateway.CallAsync("get_advisory", """{"advisory":"PYSEC-2026-4320"}"""));
        Assert.Equal("""
            GHSA-6q48-6c7w-9gw2 critical vulnerability
            title: certifi bundles emSign root CAs
            aliases: PYSEC-2026-4320
            severity: CVSS:4.0/AV:N
            weaknesses: CWE-295 Improper Certificate Validation
            published: 2026-10-20, modified 2026-10-26
            affected: pypi/certifi introduced 0 fixed 2026.10.18 (GHSA-6q48-6c7w-9gw2)
            security: 3 pending, 20 scanned
            in workspace: example.test/acme/api finding 193 2026.10.18 uv.lock open
            reference: https://example.test/advisory

            Line one.

            Line \u001b two.

            """.Replace("\r\n", "\n"), output.Render(null));
        Assert.Equal([(ToolItemKind.Advisory, (long?)null), (ToolItemKind.Finding, 193L)], output.Items.Select(x => (x.Kind, x.FindingId)));
        Assert.Contains("in workspace: [c2] example.test/acme/api finding 193", output.Render(["c1", "c2"]));
        Assert.Equal("""
            {
              "ref": "r0",
              "advisory": "GHSA-6q48-6c7w-9gw2",
              "severity": "critical",
              "classification": "vulnerability",
              "title": "certifi bundles emSign root CAs",
              "aliases": [
                "PYSEC-2026-4320"
              ],
              "scores": [
                "CVSS:4.0/AV:N"
              ],
              "weaknesses": [
                "CWE-295 Improper Certificate Validation"
              ],
              "published": "2026-10-20T00:00:00+00:00",
              "modified": "2026-10-26T00:00:00+00:00",
              "affected": [
                {
                  "package": "pypi/certifi",
                  "ranges": [
                    "introduced 0 fixed 2026.10.18"
                  ],
                  "versions": [
                    "1"
                  ],
                  "source": "GHSA-6q48-6c7w-9gw2"
                }
              ],
              "findings": [
                {
                  "ref": "r1",
                  "repository": "example.test/acme/api",
                  "finding": 193,
                  "version": "2026.10.18",
                  "path": "uv.lock",
                  "state": "open"
                }
              ],
              "moreFindings": false,
              "repositories": [
                {
                  "state": "pending",
                  "repositories": 3
                },
                {
                  "state": "scanned",
                  "repositories": 20
                }
              ],
              "references": [
                "https://example.test/advisory"
              ],
              "details": [
                "Line one.\r\n\nLine \u001B two."
              ]
            }
            """, ScriptJson.Of(output));
    }
}
