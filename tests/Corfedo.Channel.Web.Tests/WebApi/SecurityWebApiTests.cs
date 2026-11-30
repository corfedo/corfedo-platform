using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Data.Entities.Catalog;

namespace Corfedo.Channel.Web.Tests.WebApi;

public sealed class SecurityWebApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A repository without a serving build: every security and dependency route dispatches its Gateway operation, binds repeated
    // query enums and decimal-string IDs, and rejects unknown enum values and malformed IDs.
    [Fact]
    [Trait("Category", "Integration")]
    public async Task Security_routes_dispatch_the_gateway_operations_and_return_browser_shapes()
    {
        await using var f = await BrowserFixture.CreateAsync(true);
        long alpha;
        await using (var db = f.Web.SystemDb())
        {
            var repository = new Repository { TenantId = f.Tenant, Provider = ForgeProvider.GitHub, ForgeOrigin = "https://github.com", CurrentName = "corfedo/alpha",
                ExternalRepositoryId = "corfedo/alpha", CloneUrl = "https://github.com/corfedo/alpha.git", IndexingEnabled = true };
            db.Repositories.Add(repository);
            await db.SaveChangesAsync(Ct);
            alpha = repository.RepositoryId;
        }
        var tenant = f.TenantPath;
        var id = alpha.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var repositoryPath = $"{tenant}/repositories/{id}/security";
        await f.LoginAsync();
        var csrf = (await f.SessionAsync()).AntiforgeryToken;

        var overview = await ReadAsync<BrowserSecurityOverview>(await f.Get(tenant + "/security/overview"));
        Assert.Equal((0, 0), (overview.OpenFindings, overview.CriticalFindings));
        Assert.Empty(overview.NeedsAttention);
        Assert.Equal(0, (await ReadAsync<BrowserCriticalFindingCount>(await f.Get(tenant + "/security/critical-findings/count"))).OpenFindings);
        Assert.Equal(1, (await ReadAsync<BrowserSecurityOverviewCoverage>(await f.Get(tenant + "/security/overview/coverage"))).Coverage.Sum(x => x.Repositories));
        var trend = await ReadAsync<BrowserSecurityTrend>(await f.Get(tenant + "/security/overview/trend?range=Days90"));
        Assert.NotEmpty(trend.Weeks); Assert.All(trend.Weeks, x => Assert.Equal(0, x.Open)); Assert.False(trend.HasHistory);
        using (var rejected = await f.Get(tenant + "/security/overview/trend?range=Days7")) Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

        var filters = $"q=lodash&state=Open&state=Uncertain&severity=Critical&severity=High&classification=Malware&ecosystem=Npm&package=lodash"
            + "&version=4.17.20&upgrade=4.17.21&advisory=GHSA-35jh-r3h4-6jhm&sort=Newest&limit=5";
        var queue = await ReadAsync<BrowserSecurityFindingPage>(await f.Get($"{tenant}/security/findings?{filters}&repositoryId={id}"));
        Assert.Empty(queue.Findings); Assert.Null(queue.NextCursor);
        // Unknown enum names fail query binding; numeric enum values and the other inputs fail as invalid arguments.
        foreach (var invalid in new[] { "state=Closed", "severity=Severe", "sort=Oldest" })
            using (var rejected = await f.Get($"{tenant}/security/findings?{invalid}")) Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        foreach (var invalid in new[] { "state=7", "q=ab", "repositoryId=alpha", "package=lodash", "ecosystem=Npm&version=1.0.0", "ecosystem=Npm&package=lodash&upgrade=2.0.0" })
            await FailsAsync(await f.Get($"{tenant}/security/findings?{invalid}"), HttpStatusCode.BadRequest, "invalid_argument");

        using (var raw = await f.Get($"{repositoryPath}/findings?{filters}"))
        {
            Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
            using var json = JsonDocument.Parse(await raw.Content.ReadAsStringAsync(Ct));
            var coverage = json.RootElement.GetProperty("coverage");
            Assert.Equal(JsonValueKind.String, coverage.GetProperty("state").ValueKind);
            Assert.False(coverage.TryGetProperty("servingBuildId", out _));
            Assert.False(coverage.TryGetProperty("evaluatedBuildId", out _));
        }
        await FailsAsync(await f.Get($"{tenant}/repositories/alpha/security/findings"), HttpStatusCode.BadRequest, "invalid_argument");
        var state = (await ReadAsync<BrowserRepositorySecurityCoverage>(await f.Get(repositoryPath + "/coverage"))).State;
        Assert.NotEqual(BrowserSecurityState.Scanned, state);

        await FailsAsync(await f.Get($"{repositoryPath}/findings/9001"), HttpStatusCode.NotFound, "not_found");
        await FailsAsync(await f.Get($"{repositoryPath}/findings/finding"), HttpStatusCode.BadRequest, "invalid_argument");
        await FailsAsync(await f.Post($"{repositoryPath}/findings/9001/dismiss", new BrowserFindingDismiss { Reason = BrowserDismissalReason.NotUsed,
            ExpectedRevision = "1" }, csrf), HttpStatusCode.NotFound, "not_found");
        using (var unmapped = await f.Post($"{repositoryPath}/findings/9001/dismiss", new { Reason = "NotUsed", ExpectedRevision = "1", Extra = 1 }, csrf))
            Assert.Equal(HttpStatusCode.BadRequest, unmapped.StatusCode);
        await FailsAsync(await f.Post($"{repositoryPath}/findings/9001/reopen", new BrowserFindingReopen { ExpectedRevision = "1" }, csrf),
            HttpStatusCode.NotFound, "not_found");

        var advisories = await ReadAsync<BrowserAdvisoryPage>(await f.Get($"{tenant}/security/advisories?q=lodash&severity=High&severity=Medium&affected=true&limit=5"));
        Assert.Empty(advisories.Advisories); Assert.Null(advisories.NextCursor);
        Assert.Empty((await ReadAsync<BrowserAdvisoryPage>(await f.Get($"{tenant}/security/advisories?ecosystem=Npm&package=lodash"))).Advisories);
        await FailsAsync(await f.Get($"{tenant}/security/advisories?cursor=next"), HttpStatusCode.BadRequest, "invalid_argument");
        await FailsAsync(await f.Get($"{tenant}/security/advisories/GHSA-0000-0000-0000"), HttpStatusCode.NotFound, "not_found");
        Assert.Empty((await ReadAsync<BrowserAdvisoryCompletions>(await f.Get($"{tenant}/security/advisory-completions?purpose=Explore&prefix=GHSA&limit=5"))).Suggestions);
        var packageFindings = await ReadAsync<BrowserPackageFindings>(await f.Get($"{tenant}/security/package-findings?ecosystem=Npm&name=lodash"));
        Assert.Empty(packageFindings.Versions);
        Assert.Empty(packageFindings.Advisories);

        using (var raw = await f.Get($"{tenant}/packages/usage?ecosystem=Npm&name=lodash"))
        {
            Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
            using var json = JsonDocument.Parse(await raw.Content.ReadAsStringAsync(Ct));
            Assert.Equal("lodash", json.RootElement.GetProperty("canonicalName").GetString());
            Assert.False(json.RootElement.TryGetProperty("notAnalysed", out _));
        }
        using (var rejected = await f.Get($"{tenant}/packages/usage?ecosystem=Crates&name=serde")) Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var uses = await ReadAsync<BrowserPackageUsePage>(await f.Get($"{tenant}/packages/uses?ecosystem=Npm&name=%40scope%2Fname&origin=Installed&text=1.0.0&limit=5"));
        Assert.Empty(uses.Repositories); Assert.Equal(0, uses.Total);
        await FailsAsync(await f.Get($"{tenant}/packages/uses?ecosystem=Npm&name=lodash&origin=Installed"), HttpStatusCode.BadRequest, "invalid_argument");
        var directory = await ReadAsync<BrowserPackageDirectoryPage>(await f.Get($"{tenant}/packages?q=lo&ecosystem=Npm&findings=true&limit=5"));
        Assert.Equal((0, 0L), (directory.Rows.Count, directory.AnalysedRepositories));
        await FailsAsync(await f.Get($"{tenant}/packages?limit=500"), HttpStatusCode.BadRequest, "invalid_argument");
        Assert.Empty((await ReadAsync<BrowserPackageCompletions>(await f.Get($"{tenant}/packages/completions?purpose=Explore&prefix=lo"))).Suggestions);
        Assert.Empty((await ReadAsync<BrowserPackageCompletions>(await f.Get($"{tenant}/packages/completions?ecosystem=Npm&name=lodash"))).Suggestions);
        var dependencies = await ReadAsync<BrowserRepositoryDependencyPage>(await f.Get(
            $"{tenant}/repositories/{id}/dependencies?q=lo&ecosystem=Npm&package=lodash&version=4.17.21&directness=Transitive&vulnerable=true&limit=5"));
        Assert.Equal((BrowserDependencyCoverageState.NotIndexed, BrowserSecurityState.NotIndexed, 0), (dependencies.State, dependencies.SecurityState, dependencies.Rows.Count));
        using (var rejected = await f.Get($"{tenant}/repositories/{id}/dependencies?directness=Indirect")) Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        await FailsAsync(await f.Get($"{tenant}/repositories/{id}/dependencies?package=lodash"), HttpStatusCode.BadRequest, "invalid_argument");

        var projects = await ReadAsync<BrowserDependencyProjectPage>(await f.Get($"{tenant}/repositories/{id}/dependencies/projects?limit=5"));
        Assert.Equal((BrowserDependencyCoverageState.NotIndexed, BrowserSecurityState.NotIndexed, 0, (string?)null),
            (projects.State, projects.SecurityState, projects.Projects.Count, projects.Revision));
        // Tree, match and use reads need the serving build the projects named.
        await FailsAsync(await f.Get($"{tenant}/repositories/{id}/dependencies/tree?revision=r1&project=Locked&path=package-lock.json&parent=3&ancestor=1&ancestor=2"),
            HttpStatusCode.Conflict, "conflict");
        await FailsAsync(await f.Get($"{tenant}/repositories/{id}/dependencies/tree?revision=r1&project=Workflows&path=x"), HttpStatusCode.BadRequest, "invalid_argument");
        using (var rejected = await f.Get($"{tenant}/repositories/{id}/dependencies/tree?revision=r1&project=Graph")) Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        await FailsAsync(await f.Get($"{tenant}/repositories/{id}/dependencies/matches?revision=r1&q=lo&ecosystem=Npm&vulnerable=true"), HttpStatusCode.Conflict, "conflict");
        await FailsAsync(await f.Get($"{tenant}/repositories/{id}/dependencies/matches?revision=r1&q=%20"), HttpStatusCode.BadRequest, "invalid_argument");
        await FailsAsync(await f.Get($"{tenant}/repositories/{id}/dependencies/use?path=package-lock.json&ecosystem=Npm&name=lodash&origin=Installed&text=4.17.21"),
            HttpStatusCode.Conflict, "conflict");

        // The security and dependency routes serve every security operation exposed to Web and the package and repository dependency reads.
        var expected = Corfedo.Generated.Operations.Create().Operations.Where(x => x.Exposure.Contains(PlatformRole.Web)
            && (x.Request.Namespace == "Corfedo.Contracts.Vulnerabilities" || x.Request == typeof(GetPackageUsageRequest) || x.Request == typeof(ListPackageUsesRequest)
                || x.Request == typeof(ListPackageDirectoryRequest) || x.Request == typeof(CompletePackagesRequest) || x.Request == typeof(ListRepositoryDependenciesRequest)
                || x.Request == typeof(ListDependencyProjectsRequest) || x.Request == typeof(ListDependencyTreeRequest)
                || x.Request == typeof(ListDependencyMatchesRequest) || x.Request == typeof(GetDependencyUseRequest)))
            .Select(x => x.Request.Name).Order().ToArray();
        Assert.Equal(23, expected.Length);
        Assert.Subset(f.Operations.Requests.Keys.Select(x => x.Name).ToHashSet(), expected.ToHashSet());
    }

    // Browser records carry repository, finding and advisory group IDs and finding revisions as decimal strings and omit build IDs.
    [Fact]
    public void Browser_records_write_string_ids_and_omit_build_ids()
    {
        var heading = new SecurityAdvisoryHeading { GroupId = 9_007_199_254_740_993, AdvisoryId = "GHSA-35jh-r3h4-6jhm", Severity = SecuritySeverity.High,
            Classification = SecurityClassification.Vulnerability };
        var row = new SecurityFindingRow { FindingId = 41, RepositoryId = 7, RepositoryName = "corfedo/alpha", Advisory = heading, Ecosystem = DependencyEcosystem.Npm,
            PackageName = "lodash", Origin = SecurityFindingOrigin.Installed, Subject = "4.17.20", ManifestPath = "package-lock.json", Severity = SecuritySeverity.High,
            FixedVersions = ["4.17.21"], State = SecurityFindingState.Open, FirstDetectedAt = DateTimeOffset.UnixEpoch, Revision = 3 };
        var freshness = new AdvisoryFreshness { Feeds = [] };
        var detail = BrowserSecurityMapping.Detail(new GetSecurityFindingResponse { Finding = row, MatchKind = SecurityMatchKind.Range, ResolvedBuildId = Guid.NewGuid(),
            FirstDetectedBuildId = Guid.NewGuid(), LastSeenBuildId = Guid.NewGuid(), LastSeenBuildServing = true, LastSeenAt = DateTimeOffset.UnixEpoch, Matches = [],
            Instances = [], RelatedFindings = [row], CodeReadable = false, Declarations = [], EvaluatedBuildId = Guid.NewGuid(), CoverageState = RepositorySecurityState.Scanned,
            Dismissal = new() { Reason = VulnerabilityDismissalReason.NotUsed, DismissedBy = Guid.NewGuid(), DismissedAt = DateTimeOffset.UnixEpoch } });
        var coverage = BrowserSecurityMapping.Coverage(new RepositorySecurityCoverage { State = RepositorySecurityState.Scanned, ServingBuildId = Guid.NewGuid(),
            EvaluatedBuildId = Guid.NewGuid(), Partial = false, OpenFindings = 0, UncertainFindings = 0, Details = [], Freshness = freshness });
        var projects = BrowserDependencyMapping.Projects(new ListDependencyProjectsResponse { State = DependencyCoverageState.Scanned, Revision = "r1", CodeReadable = true,
            Projects = [new DependencyProject { Kind = DependencyProjectKind.Locked, Path = "package-lock.json", Ecosystem = DependencyEcosystem.Npm, Name = "", Directory = "",
                Files = [new() { Path = "package-lock.json", Kind = DependencyFileKind.Lockfile }], Direct = 1, Total = 1, DirectPackages = 1, PathNotRecorded = 0, DirectnessUnknown = 0 }], Total = 1, Packages = 1 });
        var uses = BrowserDependencyMapping.Uses(new ListPackageUsesResponse { Total = 1, Revision = "r1", Repositories = [new PackageUseRepository { RepositoryId = 7,
            RepositoryName = "corfedo/alpha", SecurityReadable = true, Uses = [new PackageUse { Path = "package-lock.json", Origin = PackageOrigin.Installed, Text = "4.17.20",
                Directness = DependencyDirectness.Transitive, Via = ["webpack"], Chained = true, OpenFindings = 1, UncertainFindings = 0, Severity = SecuritySeverity.High }] }] });

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new object[] { detail, coverage, projects, uses }, Json));
        var properties = new List<string>();
        void Walk(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
                foreach (var property in element.EnumerateObject()) { properties.Add(property.Name); Walk(property.Value); }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var item in element.EnumerateArray()) Walk(item);
        }
        Walk(json.RootElement);
        Assert.DoesNotContain(properties, x => x.Contains("build", StringComparison.OrdinalIgnoreCase) && x != "lastSeenBuildServing");
        Assert.DoesNotContain(properties, x => x is "notAnalysed" or "dismissedBy");
        var finding = json.RootElement[0].GetProperty("finding");
        Assert.Equal(("41", "7", "3", "9007199254740993"), (finding.GetProperty("findingId").GetString(), finding.GetProperty("repositoryId").GetString(),
            finding.GetProperty("revision").GetString(), finding.GetProperty("advisory").GetProperty("groupId").GetString()));
        Assert.Equal(("Range", "NotUsed"), (json.RootElement[0].GetProperty("matchKind").GetString(),
            json.RootElement[0].GetProperty("dismissal").GetProperty("reason").GetString()));
        Assert.Equal(("Locked", "Lockfile"), (json.RootElement[2].GetProperty("projects")[0].GetProperty("kind").GetString(),
            json.RootElement[2].GetProperty("projects")[0].GetProperty("files")[0].GetProperty("kind").GetString()));
        Assert.Equal("7", json.RootElement[3].GetProperty("repositories")[0].GetProperty("repositoryId").GetString());
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
            return (await response.Content.ReadFromJsonAsync<T>(Json, Ct))!;
        }
    }

    private static async Task FailsAsync(HttpResponseMessage response, HttpStatusCode status, string error)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}");
            Assert.Equal(error, JsonSerializer.Deserialize<BrowserFailure>(body, Json)!.Error);
        }
    }
}
