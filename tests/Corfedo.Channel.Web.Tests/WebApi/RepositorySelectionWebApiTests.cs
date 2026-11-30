using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Data.Entities.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Web.Tests.WebApi;

[Trait("Category", "Integration")]
// Each test takes a workspace of its own on hosts the class shares.
public sealed class RepositorySelectionWebApiTests(BrowserHosts hosts) : IClassFixture<BrowserHosts>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Repository_selection_routes_bind_queries_and_return_string_ids()
    {
        await using var f = await hosts.WorkspaceAsync(true);
        long alpha;
        await using (var db = f.Web.SystemDb())
        {
            var repositories = new[] { "corfedo/alpha", "corfedo/beta" }.Select(name => new Repository { TenantId = f.Tenant, Provider = ForgeProvider.GitHub,
                ForgeOrigin = "https://github.com", CurrentName = name, ExternalRepositoryId = name, CloneUrl = $"https://github.com/{name}.git" }).ToArray();
            db.Repositories.AddRange(repositories);
            await db.SaveChangesAsync(Ct);
            alpha = repositories[0].RepositoryId;
        }
        var scopeNames = f.TenantPath + "/scope-names";
        using (var anonymous = await f.Get(scopeNames)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await f.LoginAsync();

        var names = await ReadAsync<BrowserScopeNamePage>(await f.Get(scopeNames + "?prefix=corfedo/a&target=Repositories&limit=5"));
        var match = Assert.Single(names.Matches);
        Assert.Equal((BrowserScopeNameKind.Repository, "github.com/corfedo/alpha", alpha.ToString(System.Globalization.CultureInfo.InvariantCulture), "GitHub",
            "github.com", (Guid?)null), (match.Kind, match.Name, match.RepositoryId, match.Provider, match.ForgeHost, match.ContextId));
        using (var raw = await f.Get(scopeNames + "?prefix=github.com/corfedo/"))
        {
            Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
            using var json = JsonDocument.Parse(await raw.Content.ReadAsStringAsync(Ct));
            Assert.Equal([JsonValueKind.String, JsonValueKind.String], json.RootElement.GetProperty("matches").EnumerateArray()
                .Select(x => x.GetProperty("repositoryId").ValueKind));
            Assert.Equal(["Repository", "Repository"], json.RootElement.GetProperty("matches").EnumerateArray().Select(x => x.GetProperty("kind").GetString()));
        }
        Assert.Empty((await ReadAsync<BrowserScopeNamePage>(await f.Get(scopeNames + "?prefix=corfedo/&target=Contexts"))).Matches);
        foreach (var query in new[] { "?limit=0", "?limit=51", "?target=Everything", "?prefix=" + new string('a', 257) })
            using (var invalid = await f.Get(scopeNames + query)) Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var choices = f.TenantPath + "/repository-choices";
        var first = await ReadAsync<BrowserRepositoryChoicePage>(await f.Get(choices + "?q=CORFEDO/&limit=1"));
        var choice = Assert.Single(first.Repositories);
        Assert.Equal((alpha.ToString(System.Globalization.CultureInfo.InvariantCulture), "github.com/corfedo/alpha", "GitHub", "github.com", true),
            (choice.RepositoryId, choice.Name, choice.Provider, choice.ForgeHost, choice.CodeReadable));
        var second = await ReadAsync<BrowserRepositoryChoicePage>(await f.Get($"{choices}?q=CORFEDO/&limit=1&cursor={first.NextCursor}"));
        Assert.Equal(("github.com/corfedo/beta", (string?)null), (Assert.Single(second.Repositories).Name, second.NextCursor));
        using (var raw = await f.Get(choices))
        {
            using var json = JsonDocument.Parse(await raw.Content.ReadAsStringAsync(Ct));
            Assert.Equal(JsonValueKind.String, json.RootElement.GetProperty("repositories")[0].GetProperty("repositoryId").ValueKind);
        }
        foreach (var query in new[] { $"?q=beta&cursor={first.NextCursor}", "?limit=101", "?cursor=x" })
            using (var invalid = await f.Get(choices + query)) Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    // The directory route binds its filters, returns string IDs and PascalCase statuses, and rejects lower-case and unknown status values. A repository
    // gone from its forge is listed and counted only under the gone filter.
    [Fact]
    public async Task Repository_directory_route_binds_filters_and_returns_string_ids()
    {
        await using var f = await hosts.WorkspaceAsync(true);
        long alpha;
        await using (var db = f.Web.SystemDb())
        {
            var repositories = new[] { "corfedo/alpha", "corfedo/beta", "corfedo/gamma" }.Select(name => new Repository { TenantId = f.Tenant, Provider = ForgeProvider.GitHub,
                ForgeOrigin = "https://github.com", CurrentName = name, ExternalRepositoryId = name, CloneUrl = $"https://github.com/{name}.git" }).ToArray();
            repositories[1].IndexingEnabled = false;
            db.Repositories.AddRange(repositories);
            await db.SaveChangesAsync(Ct);
            alpha = repositories[0].RepositoryId;
            await db.Database.ExecuteSqlAsync($"""UPDATE catalog.repositories SET "GoneSince" = now() WHERE "RepositoryId" = {repositories[2].RepositoryId}""", Ct);
        }
        var directory = f.TenantPath + "/repositories";
        using (var anonymous = await f.Get(directory)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await f.LoginAsync();

        var first = await ReadAsync<BrowserRepositoryDirectoryPage>(await f.Get(directory + "?q=CORFEDO/&limit=1"));
        var entry = Assert.Single(first.Repositories);
        Assert.Equal((alpha.ToString(System.Globalization.CultureInfo.InvariantCulture), "github.com/corfedo/alpha", "GitHub", "github.com", true,
            BrowserRepositoryStatus.NotIndexed, (string?)null), (entry.RepositoryId, entry.Name, entry.Provider, entry.ForgeHost, entry.CodeReadable, entry.Status,
            entry.PublishedCommit));
        var second = await ReadAsync<BrowserRepositoryDirectoryPage>(await f.Get($"{directory}?q=CORFEDO/&limit=1&cursor={first.NextCursor}"));
        Assert.Equal(("github.com/corfedo/beta", (string?)null, 2L), (Assert.Single(second.Repositories).Name, second.NextCursor, second.Total));
        Assert.Equal(["github.com/corfedo/beta"], (await ReadAsync<BrowserRepositoryDirectoryPage>(await f.Get(directory + "?indexing=false"))).Repositories
            .Select(x => x.Name));
        Assert.Empty((await ReadAsync<BrowserRepositoryDirectoryPage>(await f.Get($"{directory}?source={Guid.NewGuid()}"))).Repositories);
        var gone = Assert.Single((await ReadAsync<BrowserRepositoryDirectoryPage>(await f.Get(directory + "?gone=true"))).Repositories);
        Assert.Equal("github.com/corfedo/gamma", gone.Name); Assert.NotNull(gone.GoneSince);
        var summary = await ReadAsync<BrowserRepositoryDirectorySummary>(await f.Get(directory + "/summary"));
        Assert.Equal((2L, 1L, 1L), (summary.Total, summary.Gone, summary.IndexingOff));
        using (var raw = await f.Get(directory))
        {
            using var json = JsonDocument.Parse(await raw.Content.ReadAsStringAsync(Ct));
            var row = json.RootElement.GetProperty("repositories")[0];
            Assert.Equal((JsonValueKind.String, "NotIndexed"), (row.GetProperty("repositoryId").ValueKind, row.GetProperty("status").GetString()));
        }
        foreach (var query in new[] { "?status=searchable", "?status=Disabled", "?indexing=off", "?source=x", "?limit=101", "?cursor=x", $"?status=Failed&cursor={first.NextCursor}",
            $"?q=CORFEDO/&limit=1&gone=true&cursor={first.NextCursor}", $"?q=CORFEDO/&limit=1&access=Code&cursor={first.NextCursor}" })
            using (var invalid = await f.Get(directory + query)) Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    // The lookup finds a repository by its canonical name or its trailing owner/name, lists the candidates of a name two forges share, with
    // a repository recreated under the same name as a separate candidate, and fails a name that matches nothing.
    [Fact]
    public async Task Repository_lookup_finds_exact_and_trailing_names_and_lists_ambiguous_candidates()
    {
        await using var f = await hosts.WorkspaceAsync(true);
        long hub, again, lab, solo;
        await using (var db = f.Web.SystemDb())
        {
            Repository Of(ForgeProvider provider, string origin, string name, string external) => new() { TenantId = f.Tenant, Provider = provider,
                ForgeOrigin = origin, CurrentName = name, ExternalRepositoryId = external, CloneUrl = $"{origin}/{name}.git" };
            var repositories = new[] { Of(ForgeProvider.GitHub, "https://github.com", "acme/api", "1"), Of(ForgeProvider.GitHub, "https://github.com", "acme/api", "2"),
                Of(ForgeProvider.GitLab, "https://gitlab.com", "acme/api", "3"), Of(ForgeProvider.GitLab, "https://gitlab.com", "acme/platform/web", "4") };
            db.Repositories.AddRange(repositories);
            await db.SaveChangesAsync(Ct);
            (hub, again, lab, solo) = (repositories[0].RepositoryId, repositories[1].RepositoryId, repositories[2].RepositoryId, repositories[3].RepositoryId);
        }
        var lookup = f.TenantPath + "/repository-lookup?name=";
        using (var anonymous = await f.Get(lookup + "acme/api")) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await f.LoginAsync();

        static string Id(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var exact = await ReadAsync<BrowserRepositoryLookup>(await f.Get(lookup + "GitLab.com/acme/api"));
        Assert.Equal((Id(lab), "https://gitlab.com", "acme/api", BrowserRepositoryStatus.NotIndexed),
            (exact.Repository!.RepositoryId, exact.Repository.ForgeOrigin, exact.Repository.Name, exact.Repository.Status));
        Assert.Contains("MetadataRead", exact.Repository.Permissions);
        Assert.Empty(exact.Candidates);
        var trailing = await ReadAsync<BrowserRepositoryLookup>(await f.Get(lookup + Uri.EscapeDataString("platform/web")));
        Assert.Equal((Id(solo), "acme/platform/web"), (trailing.Repository!.RepositoryId, trailing.Repository.Name));
        using (var raw = await f.Get(lookup + Uri.EscapeDataString("platform/web")))
        {
            using var json = JsonDocument.Parse(await raw.Content.ReadAsStringAsync(Ct));
            Assert.Equal(JsonValueKind.String, json.RootElement.GetProperty("repository").GetProperty("repositoryId").ValueKind);
        }
        var ambiguous = await ReadAsync<BrowserRepositoryLookup>(await f.Get(lookup + "acme/api"));
        Assert.Null(ambiguous.Repository);
        Assert.Equal([(Id(hub), "github.com/acme/api"), (Id(again), "github.com/acme/api"), (Id(lab), "gitlab.com/acme/api")],
            ambiguous.Candidates.Select(x => (x.RepositoryId, x.Name)));
        var repeated = await ReadAsync<BrowserRepositoryLookup>(await f.Get(lookup + "github.com/acme/api"));
        Assert.Equal([Id(hub), Id(again)], repeated.Candidates.Select(x => x.RepositoryId));
        using (var missing = await f.Get(lookup + "acme/missing")) Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using (var partial = await f.Get(lookup + "cme/api")) Assert.Equal(HttpStatusCode.NotFound, partial.StatusCode);
        using (var invalid = await f.Get(lookup + new string('a', 1025))) Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    // The README route reads the repository first: one without a published build has no README to read, and an unknown repository fails as
    // the repository read does.
    [Fact]
    public async Task Repository_readme_route_reports_a_repository_without_a_published_build()
    {
        await using var f = await hosts.WorkspaceAsync(true);
        long id;
        await using (var db = f.Web.SystemDb())
        {
            var repository = new Repository { TenantId = f.Tenant, Provider = ForgeProvider.GitHub, ForgeOrigin = "https://github.com", CurrentName = "acme/api",
                ExternalRepositoryId = "acme/api", CloneUrl = "https://github.com/acme/api.git" };
            db.Repositories.Add(repository);
            await db.SaveChangesAsync(Ct);
            id = repository.RepositoryId;
        }
        var path = $"{f.TenantPath}/repositories/{id}/readme";
        using (var anonymous = await f.Get(path)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await f.LoginAsync();

        using (var raw = await f.Get(path))
        {
            Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
            using var json = JsonDocument.Parse(await raw.Content.ReadAsStringAsync(Ct));
            Assert.Equal("NotPublished", json.RootElement.GetProperty("status").GetString());
            Assert.False(json.RootElement.TryGetProperty("file", out var file) && file.ValueKind != JsonValueKind.Null);
        }
        Assert.DoesNotContain(f.Operations.Requests.Keys, x => x == typeof(Corfedo.Contracts.Search.ListCodeTreeRequest));
        using (var unknown = await f.Get($"{f.TenantPath}/repositories/{id + 1}/readme")) Assert.Equal(HttpStatusCode.Forbidden, unknown.StatusCode);
        using (var repository = await f.Get($"{f.TenantPath}/repositories/{id + 1}")) Assert.Equal(HttpStatusCode.Forbidden, repository.StatusCode);
        using (var invalid = await f.Get($"{f.TenantPath}/repositories/api/readme")) Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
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
