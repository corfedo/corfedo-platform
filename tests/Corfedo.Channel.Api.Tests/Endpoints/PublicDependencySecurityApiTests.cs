using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Corfedo.Channel.Api.Tests.Ai;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Testing.Catalog;

namespace Corfedo.Channel.Api.Tests.Endpoints;

[Trait("Category", "Integration")]
public sealed class PublicDependencySecurityApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A repository the person reads only as a security reader resolves by name for dependency and security reads. Reads answer JSON by
    // default and the tool text when the request prefers text/plain; a connection without a read's scope gets missing_scope naming it.
    [Fact]
    public async Task Reads_resolve_names_with_their_permission_and_answer_json_or_text()
    {
        await using var f = await AiApiFixture.CreateAsync(true);
        var repository = await CatalogTestData.AddRepositoryAsync(f.World.Identity, external: "security");
        await using (var db = f.World.Identity.TenantDb())
        {
            db.RepositoryActorGrants.Add(new RepositoryActorGrant { TenantId = f.World.Identity.Tenant, ActorId = f.World.Identity.Actor, RepositoryId = repository,
                Role = RepositoryRole.SecurityReader });
            await db.SaveChangesAsync(Ct);
        }
        using var client = f.Client(await f.AuthorizeAsync($"{ClientScopes.RepositoriesDependenciesRead} {ClientScopes.RepositoriesSecurityRead}"));

        var dependencies = await JsonAsync(client, "dependencies", new { repository = "security" });
        Assert.EndsWith("corfedo/security", dependencies.GetProperty("repository").GetString());
        Assert.Equal(("notIndexed", "notIndexed", 0), (dependencies.GetProperty("state").GetString(), dependencies.GetProperty("securityState").GetString(),
            dependencies.GetProperty("dependencies").GetArrayLength()));
        Assert.Contains("corfedo/security", await TextAsync(client, "dependencies", new { repository = "security" }));
        // The coverage state comes as a header too, so a text answer carries it.
        foreach (var accept in new[] { "application/json", "text/plain" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/dependencies") { Content = JsonContent.Create(new { repository = "security" }, options: ApiJson.Options) };
            request.Headers.Accept.ParseAdd(accept);
            using var response = await client.SendAsync(request, Ct);
            Assert.Equal("notIndexed", Assert.Single(response.Headers.GetValues("X-Corfedo-Coverage")));
        }

        var findings = await JsonAsync(client, "security/findings", new { repository = "security", states = new[] { "open" }, severities = new[] { "critical" } });
        Assert.Equal(0, findings.GetProperty("findings").GetArrayLength());
        Assert.False(findings.TryGetProperty("nextCursor", out var cursor) && cursor.ValueKind != JsonValueKind.Null);
        await TextAsync(client, "security/findings", new { repository = "security" });
        Assert.Equal(0, (await JsonAsync(client, "security/advisories", new { query = "GHSA" })).GetProperty("advisories").GetArrayLength());
        Assert.Equal(0, (await JsonAsync(client, "security/package-findings", new { ecosystem = "npm", name = "lodash" })).GetProperty("versions").GetArrayLength());
        Assert.Equal(0, (await JsonAsync(client, "packages/complete", new { prefix = "lod" })).GetProperty("packages").GetArrayLength());
        using (var unknown = await client.GetAsync("/api/v1/security/advisories/GHSA-0000-0000-0000", Ct))
            await PublicApiServer.ErrorAsync(unknown, HttpStatusCode.NotFound, "not_found");
        using (var finding = await AiApiFixture.PostAsync(client, "security/finding", new { repository = "security", findingId = "9001" }))
            await PublicApiServer.ErrorAsync(finding, HttpStatusCode.NotFound, "not_found");
        using (var invalid = await AiApiFixture.PostAsync(client, "security/finding", new { repository = "security", findingId = "finding" }))
            await PublicApiServer.ErrorAsync(invalid, HttpStatusCode.BadRequest, "invalid_argument");
        using (var unnamed = await AiApiFixture.PostAsync(client, "dependencies", new { repository = "missing" }))
            Assert.Equal(HttpStatusCode.NotFound, unnamed.StatusCode);

        // Code read alone holds neither read; the security reader's repository is not one it can name.
        using var reader = f.Client(await f.AuthorizeAsync(ClientScopes.RepositoriesCodeRead));
        foreach (var (path, scope) in new[] { ("dependencies", ClientScopes.RepositoriesDependenciesRead), ("packages/usage", ClientScopes.RepositoriesDependenciesRead),
            ("security/findings", ClientScopes.RepositoriesSecurityRead), ("security/advisories", ClientScopes.RepositoriesSecurityRead) })
            using (var denied = await AiApiFixture.PostAsync(reader, path, new { repository = "security", ecosystem = "npm", name = "lodash" }))
                Assert.Equal(scope, (await PublicApiServer.ErrorAsync(denied, HttpStatusCode.Forbidden, "missing_scope")).Scope);
        using (var denied = await reader.GetAsync("/api/v1/security/advisories/GHSA-0000-0000-0000", Ct))
            Assert.Equal(ClientScopes.RepositoriesSecurityRead, (await PublicApiServer.ErrorAsync(denied, HttpStatusCode.Forbidden, "missing_scope")).Scope);

        // Dependency read alone lists dependencies without the security fields.
        using var dependencyReader = f.Client(await f.AuthorizeAsync(ClientScopes.RepositoriesDependenciesRead));
        Assert.False((await JsonAsync(dependencyReader, "dependencies", new { repository = "security" })).TryGetProperty("securityState", out var state)
            && state.ValueKind != JsonValueKind.Null);
        using (var denied = await AiApiFixture.PostAsync(dependencyReader, "security/findings", new { }))
            Assert.Equal(ClientScopes.RepositoriesSecurityRead, (await PublicApiServer.ErrorAsync(denied, HttpStatusCode.Forbidden, "missing_scope")).Scope);
    }

    private static async Task<JsonElement> JsonAsync(HttpClient client, string path, object body)
    {
        using var response = await AiApiFixture.PostAsync(client, path, body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static async Task<string> TextAsync(HttpClient client, string path, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/" + path) { Content = JsonContent.Create(body, options: ApiJson.Options) };
        request.Headers.Accept.ParseAdd("text/plain");
        request.Headers.Accept.ParseAdd("application/json; q=0.5");
        using var response = await client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadAsStringAsync(Ct);
    }
}
