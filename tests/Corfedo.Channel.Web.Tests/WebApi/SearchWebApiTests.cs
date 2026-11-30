using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Testing.Processes;

namespace Corfedo.Channel.Web.Tests.WebApi;

[Trait("Category", "Integration")]
// Each test takes a workspace of its own on hosts the class shares.
public sealed class SearchWebApiTests(BrowserHosts hosts) : IClassFixture<BrowserHosts>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A repository without a serving build: search routes dispatch and map without an engine.
    [Fact]
    public async Task Search_routes_dispatch_the_gateway_operations_and_return_browser_shapes()
    {
        await using var f = await hosts.WorkspaceAsync(true);
        long alpha;
        await using (var db = f.Web.SystemDb())
        {
            var repository = new Repository { TenantId = f.Tenant, Provider = ForgeProvider.GitHub, ForgeOrigin = "https://github.com", CurrentName = "corfedo/alpha",
                ExternalRepositoryId = "corfedo/alpha", CloneUrl = "https://github.com/corfedo/alpha.git" };
            db.Repositories.Add(repository);
            await db.SaveChangesAsync(Ct);
            alpha = repository.RepositoryId;
        }
        var search = f.TenantPath + "/search";
        using (var anonymous = await f.Get(search + "/history")) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        var id = alpha.ToString(System.Globalization.CultureInfo.InvariantCulture);

        using (var forged = await f.Post(search + "/code", new BrowserCodeSearch { Query = "needle" })) Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        var page = await ReadAsync<BrowserCodeSearchPage>(await f.Post(search + "/code",
            new BrowserCodeSearch { Query = "needle", RecordHistory = true }, session.AntiforgeryToken));
        Assert.Equal((BrowserCodeSearchStatus.Unavailable, BrowserCodeResultType.File, 1, 1), (page.Status, page.ResultType, page.Coverage.Total, page.Coverage.Unavailable));
        var coverage = Assert.Single(page.Repositories);
        Assert.Equal((id, "github.com/corfedo/alpha", BrowserSearchCoverageState.Unavailable), (coverage.RepositoryId, coverage.Repository, coverage.State));
        Assert.Equal(1, page.Scope!.IncludedCount);
        Assert.Empty(page.Results);

        // A page has no route, count or facets, whatever the text holds.
        using (var raw = await f.Post(search + "/code", new BrowserCodeSearch { Query = "needle OR haystack" }, session.AntiforgeryToken))
        {
            using var json = JsonDocument.Parse(await raw.Content.ReadAsStringAsync(Ct));
            foreach (var removed in new[] { "route", "routeCause", "count", "facets", "languageFacets" })
                Assert.False(json.RootElement.TryGetProperty(removed, out _), removed);
        }

        // type:repo lists the repositories whose names match, without an engine.
        var repositories = await ReadAsync<BrowserCodeSearchPage>(await f.Post(search + "/code",
            new BrowserCodeSearch { Query = "type:repo alpha", RecordHistory = true }, session.AntiforgeryToken));
        var row = Assert.Single(repositories.Results);
        Assert.Equal((BrowserCodeResultType.Repository, BrowserCodeSearchResultKind.Repository, id, "github.com/corfedo/alpha"),
            (repositories.ResultType, row.Kind, row.RepositoryId, row.Repository));
        using (var raw = await f.Post(search + "/code", new BrowserCodeSearch { Query = "type:repo alpha" }, session.AntiforgeryToken))
        {
            using var json = JsonDocument.Parse(await raw.Content.ReadAsStringAsync(Ct));
            Assert.Equal(("Repository", JsonValueKind.String), (json.RootElement.GetProperty("results")[0].GetProperty("kind").GetString(),
                json.RootElement.GetProperty("results")[0].GetProperty("repositoryId").ValueKind));
        }
        using (var invalid = await f.Post(search + "/code", new BrowserCodeSearch { Query = "(needle" }, session.AntiforgeryToken))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal("invalid_argument", (await invalid.Content.ReadFromJsonAsync<BrowserFailure>(Json, Ct))!.Error);
        }
        foreach (var route in new[] { "/grep", "/modules", "/modules/explain" })
            using (var removed = await f.Post(search + route, new BrowserCodeSearch { Query = "needle" }, session.AntiforgeryToken))
                Assert.NotEqual(HttpStatusCode.OK, removed.StatusCode);

        // The browser addresses repositories by identifier; the response carries the canonical name.
        var file = await ReadAsync<BrowserSourceFile>(await f.Get(search + $"/file?repositoryId={id}&path=README.md&startLine=1&endLine=20"));
        Assert.Equal(("github.com/corfedo/alpha", "README.md"), (file.Repository, file.Path));
        Assert.NotEqual(BrowserCodeReadStatus.Found, file.Status);
        foreach (var query in new[] { $"repositoryId={id}&path=README.md&endLine=20", "repositoryId=alpha&path=README.md" })
            using (var invalid = await f.Get(search + "/file?" + query)) Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var other = await f.Get(search + $"/file?repositoryId={alpha + 1}&path=README.md"))
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        var tree = await ReadAsync<BrowserCodeTree>(await f.Get(search + $"/tree?repositoryId={id}&directory=src&pageSize=10"));
        Assert.Equal(("github.com/corfedo/alpha", BrowserCodeReadStatus.Unavailable), (tree.Repository, tree.Status));
        Assert.Empty(tree.Entries);
        var symbols = await ReadAsync<BrowserFileSymbols>(await f.Get(search + $"/symbols?repositoryId={id}&path=src/lib.rs"));
        Assert.Equal(("github.com/corfedo/alpha", "src/lib.rs", BrowserCodeReadStatus.Unavailable), (symbols.Repository, symbols.Path, symbols.Status));
        Assert.Empty(symbols.Symbols);
        var lookup = await ReadAsync<BrowserSymbolLookup>(await f.Get(search + $"/symbols/lookup?repositoryId={id}&name=claim&limit=5"));
        Assert.Equal(BrowserCodeSearchStatus.Unavailable, lookup.Status);
        Assert.Empty(lookup.Matches);
        foreach (var query in new[] { "/tree?repositoryId=alpha", "/symbols?repositoryId=" + id, "/symbols/lookup?repositoryId=" + id })
            using (var invalid = await f.Get(search + query)) Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Subset(f.Operations.Requests.Keys.ToHashSet(),
            new HashSet<Type> { typeof(Corfedo.Contracts.Search.ListCodeTreeRequest), typeof(Corfedo.Contracts.Search.ListCodeSymbolsRequest),
                typeof(Corfedo.Contracts.Search.LookupCodeSymbolsRequest) });
        var completions = await ReadAsync<BrowserCodeCompletions>(await f.Get(search + "/completions?field=Path&prefix=src"));
        Assert.Empty(completions.Suggestions);
        using (var invalid = await f.Get(search + "/completions?field=Everything&prefix=src")) Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        // The Gateway records history asynchronously from its search read event, so the history lists the recorded search some time after the response.
        BrowserSearchHistory history = null!;
        await Eventual.UntilAsync(async () =>
        {
            history = await ReadAsync<BrowserSearchHistory>(await f.Get(search + "/history"));
            return history.Entries.Any(x => x.Query == "type:repo alpha");
        }, "history to list the recorded search");
        Assert.True(history.KeepSearchHistory);
        Assert.Equal(0, (await ReadAsync<BrowserSearchHistoryRemoved>(await f.Post(search + $"/history/{Guid.NewGuid()}/remove", new { }, session.AntiforgeryToken))).Removed);
        Assert.Equal(history.Entries.Count, (await ReadAsync<BrowserSearchHistoryRemoved>(await f.Post(search + "/history/clear", new { }, session.AntiforgeryToken))).Removed);
        Assert.Empty((await ReadAsync<BrowserSearchHistory>(await f.Get(search + "/history"))).Entries);
    }

    // The tally route dispatches search.tally with the query text and returns the browser shape: a repository without a serving build is
    // not searched, so the tally is incomplete. Symbol and repository-name searches have no tally.
    [Fact]
    public async Task Tally_route_dispatches_the_gateway_operation_and_returns_the_browser_shape()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        long alpha;
        await using (var db = f.Web.SystemDb())
        {
            var repository = new Repository { TenantId = f.Tenant, Provider = ForgeProvider.GitHub, ForgeOrigin = "https://github.com", CurrentName = "corfedo/alpha",
                ExternalRepositoryId = "corfedo/alpha", CloneUrl = "https://github.com/corfedo/alpha.git" };
            db.Repositories.Add(repository);
            await db.SaveChangesAsync(Ct);
            alpha = repository.RepositoryId;
        }
        var tally = f.TenantPath + "/search/tally";
        using (var anonymous = await f.Post(tally, new BrowserCodeTally { Query = "needle" })) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        using (var forged = await f.Post(tally, new BrowserCodeTally { Query = "needle" })) Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        var result = await ReadAsync<BrowserCodeTallyResult>(await f.Post(tally, new BrowserCodeTally { Query = "needle lang:rust" }, session.AntiforgeryToken));
        Assert.Equal((false, 0UL), (result.Complete, result.Files));
        Assert.Empty(result.Repositories); Assert.Empty(result.Languages);
        var gap = Assert.Single(result.NotSearched);
        Assert.Equal((alpha.ToString(System.Globalization.CultureInfo.InvariantCulture), "github.com/corfedo/alpha", BrowserSearchCoverageFailure.NotIndexed),
            (gap.RepositoryId, gap.Repository, gap.Failure));
        Assert.Contains(typeof(Corfedo.Contracts.Search.TallyCodeRequest), f.Operations.Requests.Keys);
        using (var raw = await f.Post(tally, new BrowserCodeTally { Query = "needle" }, session.AntiforgeryToken))
        {
            using var json = JsonDocument.Parse(await raw.Content.ReadAsStringAsync(Ct));
            Assert.Equal(("NotIndexed", JsonValueKind.String), (json.RootElement.GetProperty("notSearched")[0].GetProperty("failure").GetString(),
                json.RootElement.GetProperty("notSearched")[0].GetProperty("repositoryId").ValueKind));
        }
        foreach (var query in new[] { "type:symbol Example", "type:repo alpha", "(needle" })
            using (var invalid = await f.Post(tally, new BrowserCodeTally { Query = query }, session.AntiforgeryToken))
            {
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
                Assert.Equal("invalid_argument", (await invalid.Content.ReadFromJsonAsync<BrowserFailure>(Json, Ct))!.Error);
            }
    }

    // An administrator receives diagnostics only when asking for them and while the tenant setting allows administrators or everyone.
    [Fact]
    public async Task Search_diagnostics_follow_the_request_flag_and_the_tenant_setting()
    {
        await using var f = await hosts.WorkspaceAsync(false);
        await using (var db = f.Web.SystemDb())
        {
            db.Repositories.Add(new Repository { TenantId = f.Tenant, Provider = ForgeProvider.GitHub, ForgeOrigin = "https://github.com", CurrentName = "corfedo/alpha",
                ExternalRepositoryId = "corfedo/alpha", CloneUrl = "https://github.com/corfedo/alpha.git" });
            await db.SaveChangesAsync(Ct);
        }
        await f.LoginAsync();
        var session = await f.SessionAsync();
        async Task<BrowserSearchDiagnostics?> Search(bool include) => (await ReadAsync<BrowserCodeSearchPage>(await f.Post(f.TenantPath + "/search/code",
            new BrowserCodeSearch { Query = "needle", IncludeDiagnostics = include }, session.AntiforgeryToken))).Diagnostics;
        async Task Set(BrowserSearchDiagnosticsSetting setting) => Assert.Equal(setting, (await ReadAsync<BrowserSearchDiagnosticsChange>(await f.Post(
            f.TenantPath + "/settings/search-diagnostics", new BrowserSearchDiagnosticsChange { Setting = setting }, session.AntiforgeryToken))).Setting);

        var tenant = await ReadAsync<BrowserTenantOverview>(await f.Get(f.WorkspacePath));
        Assert.Equal((true, BrowserSearchDiagnosticsSetting.Administrators), (tenant.SearchDiagnosticsAllowed, tenant.SearchDiagnostics));
        Assert.Null(await Search(false));
        var diagnostics = await Search(true);
        Assert.NotNull(diagnostics); Assert.True(diagnostics.Phases.TotalUs >= diagnostics.Phases.ExecuteUs);
        await Set(BrowserSearchDiagnosticsSetting.None);
        Assert.False((await ReadAsync<BrowserTenantOverview>(await f.Get(f.WorkspacePath))).SearchDiagnosticsAllowed);
        // Search reads the cached tenant settings, which follow a change through the change feed.
        await Eventual.UntilAsync(async () => await Search(true) is null, "search to follow the None setting");
        await Set(BrowserSearchDiagnosticsSetting.Everyone);
        await Eventual.UntilAsync(async () => await Search(true) is not null, "search to follow the Everyone setting");
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        using (response)
        {
            Assert.True(response.StatusCode == status, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
            return (await response.Content.ReadFromJsonAsync<T>(Json, Ct))!;
        }
    }
}
