using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Data.Entities.Catalog;

namespace Corfedo.Channel.Web.Tests.WebApi;

[Trait("Category", "Integration")]
public sealed class ContextWebApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Context_routes_list_read_create_change_and_delete_contexts_and_search_names_their_owner()
    {
        await using var f = await BrowserFixture.CreateAsync(true);
        string alpha, beta;
        await using (var db = f.Web.SystemDb())
        {
            Repository Add(string name) => db.Repositories.Add(new Repository { TenantId = f.Tenant, Provider = ForgeProvider.GitHub, ForgeOrigin = "https://github.com",
                CurrentName = name, ExternalRepositoryId = name, CloneUrl = $"https://github.com/{name}.git" }).Entity;
            var (a, b) = (Add("corfedo/alpha"), Add("corfedo/beta"));
            await db.SaveChangesAsync(Ct);
            (alpha, beta) = (a.RepositoryId.ToString(CultureInfo.InvariantCulture), b.RepositoryId.ToString(CultureInfo.InvariantCulture));
        }
        var contexts = f.TenantPath + "/contexts";
        using (var anonymous = await f.Get(contexts)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await f.LoginAsync();
        var csrf = (await f.SessionAsync()).AntiforgeryToken;

        var create = new BrowserContextCreate { Name = "Backend services", Owner = BrowserContextOwner.Personal, RepositoryIds = [alpha] };
        using (var forged = await f.Post(contexts, create)) Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        var personal = await ReadAsync<BrowserContextSummary>(await f.Post(contexts, create, csrf), HttpStatusCode.Created);
        Assert.Equal(("Backend services", BrowserContextOwner.Personal, 1, 0, true), (personal.Name, personal.Owner, personal.RepositoryCount, personal.InaccessibleCount, personal.Manageable));
        await FailsAsync(await f.Post(contexts, create with { Name = "backend SERVICES" }, csrf), HttpStatusCode.Conflict, "A context named \"backend SERVICES\" already exists.");
        var workspace = await ReadAsync<BrowserContextSummary>(await f.Post(contexts, create with { Owner = BrowserContextOwner.Workspace, Description = "Shared" }, csrf),
            HttpStatusCode.Created);
        Assert.Equal((BrowserContextOwner.Workspace, "Shared"), (workspace.Owner, workspace.Description));

        var list = await ReadAsync<BrowserContextList>(await f.Get(contexts));
        Assert.Equal([(personal.ContextId, BrowserContextOwner.Personal), (workspace.ContextId, BrowserContextOwner.Workspace)],
            list.Contexts.Select(x => (x.ContextId, x.Owner)));

        var changed = await ReadAsync<BrowserContextSummary>(await f.Post($"{contexts}/{personal.ContextId}",
            new BrowserContextChange { Revision = personal.Revision, Name = "Services", Add = [beta], Remove = [alpha] }, csrf));
        Assert.Equal(("Services", 1), (changed.Name, changed.RepositoryCount));
        Assert.NotEqual(personal.Revision, changed.Revision);
        await FailsAsync(await f.Post($"{contexts}/{personal.ContextId}", new BrowserContextChange { Revision = personal.Revision, Name = "Stale" }, csrf),
            HttpStatusCode.Conflict, "The context changed. Reload it and try again.");
        var read = await ReadAsync<BrowserContext>(await f.Get($"{contexts}/{personal.ContextId}"));
        var repository = Assert.Single(read.Repositories);
        Assert.Equal((beta, "github.com/corfedo/beta", "github.com"), (repository.RepositoryId, repository.Name, repository.ForgeHost));
        using (var unknown = await f.Get($"{contexts}/{Guid.NewGuid()}")) Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        // The personal context wins over the workspace context of the same name; search names the context it used with its owner.
        await ReadAsync<BrowserContextSummary>(await f.Post($"{contexts}/{changed.ContextId}",
            new BrowserContextChange { Revision = changed.Revision, Name = "Backend services" }, csrf));
        var names = await ReadAsync<BrowserScopeNamePage>(await f.Get(f.TenantPath + "/scope-names?prefix=back&target=Contexts"));
        var name = Assert.Single(names.Matches);
        Assert.Equal((personal.ContextId, BrowserContextOwner.Personal), (name.ContextId, name.Owner));
        var page = await ReadAsync<BrowserCodeSearchPage>(await f.Post(f.TenantPath + "/search/code",
            new BrowserCodeSearch { Query = "context:\"Backend services\" type:repo" }, csrf));
        var used = Assert.Single(page.Scope!.Contexts);
        Assert.Equal((personal.ContextId, "Backend services", BrowserContextOwner.Personal), (used.ContextId, used.Name, used.Owner));
        Assert.Equal(beta, Assert.Single(page.Results).RepositoryId);

        var current = await ReadAsync<BrowserContext>(await f.Get($"{contexts}/{personal.ContextId}"));
        using (var deleted = await f.Post($"{contexts}/{personal.ContextId}/delete", new BrowserContextDelete { Revision = current.Context.Revision }, csrf))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal([workspace.ContextId], (await ReadAsync<BrowserContextList>(await f.Get(contexts))).Contexts.Select(x => x.ContextId));
    }

    private static async Task FailsAsync(HttpResponseMessage response, HttpStatusCode status, string message)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}");
            Assert.Equal(message, JsonSerializer.Deserialize<BrowserFailure>(body, Json)!.Message);
        }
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
