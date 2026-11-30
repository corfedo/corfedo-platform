using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Corfedo.Channel.Api.Tests.Ai;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Testing.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Api.Tests.Endpoints;

[Trait("Category", "Integration")]
public sealed class PublicContextApiTests
{
    private const string Scopes = "corfedo:tenant:contexts:read corfedo:tenant:contexts:write corfedo:tenant:workspace-contexts:write "
        + "corfedo:repositories:code:read offline_access";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Context_routes_select_repositories_by_id_or_name_and_change_and_delete_at_the_revision()
    {
        await using var f = await AiApiFixture.CreateAsync(true);
        long alpha, beta;
        await using (var db = f.TenantDb())
        {
            var repositories = new[] { "corfedo/alpha", "corfedo/beta", "corfedo/tool", "acme/tool" }.Select((name, i) =>
            {
                var repository = CatalogTestData.NewRepository(f.World.Identity.Tenant, "contexts-" + i);
                repository.CurrentName = name;
                return repository;
            }).ToArray();
            db.AddRange(repositories);
            await db.SaveChangesAsync(Ct);
            (alpha, beta) = (repositories[0].RepositoryId, repositories[1].RepositoryId);
            db.RepositoryActorGrants.AddRange(repositories.Select(x => new RepositoryActorGrant
            {
                TenantId = x.TenantId, RepositoryId = x.RepositoryId, ActorId = f.World.Identity.Actor, Role = RepositoryRole.Reader
            }));
            await db.SaveChangesAsync(Ct);
        }
        using var client = f.Client(await f.AuthorizeAsync(Scopes));
        var id = (long value) => value.ToString(CultureInfo.InvariantCulture);

        using (var created = await AiApiFixture.PostAsync(client, "contexts", new
        {
            name = "Backend", owner = "personal", repositories = new object[] { new { kind = "id", repositoryId = id(alpha) }, new { kind = "name", name = "corfedo/beta" } }
        }))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var context = (await created.Content.ReadFromJsonAsync<SavedContext>(ApiJson.Options, Ct))!;
            Assert.Equal(("Backend", ContextOwner.Personal, 2, 0, true), (context.Name, context.Owner, context.RepositoryCount, context.InaccessibleCount, context.Manageable));
        }
        using (var ambiguous = await AiApiFixture.PostAsync(client, "contexts", new
        {
            name = "Tools", owner = "personal", repositories = new[] { new { kind = "name", name = "tool" } }
        }))
            Assert.Equal(["github.com/acme/tool", "github.com/corfedo/tool"],
                (await PublicApiServer.ErrorAsync(ambiguous, HttpStatusCode.BadRequest, "ambiguous_repository")).Candidates);
        using (var glob = await AiApiFixture.PostAsync(client, "contexts", new
        {
            name = "Globbed", owner = "personal", repositories = new[] { new { kind = "glob", pattern = "corfedo/*" } }
        }))
            await PublicApiServer.ErrorAsync(glob, HttpStatusCode.BadRequest, "invalid_argument");
        // A member's consent cannot grant the workspace scope's permission; an administrator manages workspace contexts.
        using (var member = await AiApiFixture.PostAsync(client, "contexts", new { name = "Backend", owner = "workspace" }))
            await PublicApiServer.ErrorAsync(member, HttpStatusCode.Forbidden, "permission_denied");
        await using (var db = f.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.TenantId == f.World.Identity.Tenant && x.ActorId == f.World.Identity.Actor, Ct)).Role = MembershipRole.Administrator;
            await db.SaveChangesAsync(Ct);
        }
        using var administrator = f.Client(await f.AuthorizeAsync(Scopes));
        using (var workspace = await AiApiFixture.PostAsync(administrator, "contexts", new { name = "Backend", owner = "workspace" }))
            Assert.Equal(HttpStatusCode.Created, workspace.StatusCode);

        var list = (await client.GetFromJsonAsync<SavedContextList>("/api/v1/contexts", ApiJson.Options, Ct))!;
        Assert.Equal([ContextOwner.Personal, ContextOwner.Workspace], list.Contexts.Select(x => x.Owner));
        var personal = list.Contexts[0];

        using (var lookup = await AiApiFixture.PostAsync(client, "scope/lookup", new { prefix = "back", target = "contexts" }))
        {
            var match = Assert.IsType<ContextNameSuggestion>(Assert.Single((await lookup.Content.ReadFromJsonAsync<ScopeNameSuggestions>(ApiJson.Options, Ct))!.Matches));
            Assert.Equal((personal.ContextId, ContextOwner.Personal), (match.ContextId, match.Owner));
        }

        using var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/contexts/{personal.ContextId}")
        {
            Content = JsonContent.Create(new { revision = personal.Revision, name = "Services", remove = new[] { new { kind = "name", name = "alpha" } } }, options: ApiJson.Options)
        };
        SavedContext changed;
        using (var response = await client.SendAsync(patch, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            changed = (await response.Content.ReadFromJsonAsync<SavedContext>(ApiJson.Options, Ct))!;
        }
        Assert.Equal(("Services", 1), (changed.Name, changed.RepositoryCount));
        var detail = (await client.GetFromJsonAsync<SavedContextDetail>($"/api/v1/contexts/{personal.ContextId}", ApiJson.Options, Ct))!;
        var repository = Assert.Single(detail.Repositories);
        Assert.Equal((id(beta), "github.com/corfedo/beta"), (repository.RepositoryId, repository.Name));

        using (var stale = await client.DeleteAsync($"/api/v1/contexts/{personal.ContextId}?revision={personal.Revision}", Ct))
            await PublicApiServer.ErrorAsync(stale, HttpStatusCode.Conflict, "revision_changed");
        using (var missing = await client.DeleteAsync($"/api/v1/contexts/{personal.ContextId}", Ct))
            await PublicApiServer.ErrorAsync(missing, HttpStatusCode.BadRequest, "invalid_argument");
        using (var deleted = await client.DeleteAsync($"/api/v1/contexts/{personal.ContextId}?revision={changed.Revision}", Ct))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using (var gone = await client.GetAsync($"/api/v1/contexts/{personal.ContextId}", Ct))
            await PublicApiServer.ErrorAsync(gone, HttpStatusCode.NotFound, "not_found");
    }
}
