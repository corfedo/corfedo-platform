using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web.Tests.WebApi;

[Trait("Category", "Integration")]
public sealed class ApiKeyWebApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } };

    [Fact]
    public async Task Api_key_routes_require_sessions_csrf_strict_public_keys_and_map_bindings()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await BrowserFixture.CreateAsync(true);
        using var first = new ApiKeySigningKey(); using var second = new ApiKeySigningKey();
        var input = new BrowserPersonalApiKeyCreate { Label = "Automation", Capabilities = ["corfedo:repositories:code:read"],
            RepositorySelection = new() { Mode = BrowserRepositorySelectionMode.All, RepositoryIds = [] }, PublicKey = first.Public, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30) };
        using (var anonymous = await f.Post(f.TenantPath + "/api-keys", input)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using (var anonymous = await f.Get(f.TenantPath + "/api-keys/repository-choices?capabilities=corfedo:repositories:code:read")) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await f.LoginAsync(); var session = await f.SessionAsync();
        using (var csrf = await f.Post(f.TenantPath + "/api-keys", input)) Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        using (var unknown = await f.Post(f.TenantPath + "/api-keys", new { input.Label, input.Capabilities, input.RepositorySelection, input.ExpiresAt, input.PublicKey, actorId = Guid.NewGuid() }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using (var privateKey = await f.Post(f.TenantPath + "/api-keys", new { input.Label, input.Capabilities, input.RepositorySelection, input.ExpiresAt,
            publicKey = new { kty = first.Public.Kty, crv = first.Public.Crv, x = first.Public.X, y = first.Public.Y, d = "private" } }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.BadRequest, privateKey.StatusCode);
        using (var noExpiry = await f.Post(f.TenantPath + "/api-keys", new { input.Label, input.Capabilities, input.RepositorySelection, input.PublicKey }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.BadRequest, noExpiry.StatusCode);
        using var created = await f.Post(f.TenantPath + "/api-keys", input, session.AntiforgeryToken, second: true);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode); Assert.Equal("no-store", created.Headers.CacheControl!.ToString());
        var key = (await created.Content.ReadFromJsonAsync<BrowserApiKeyCreated>(Json, ct))!;
        Assert.Equal(session.ActorId, key.ActorId); Assert.Equal(f.Tenant, key.TenantId); Assert.Equal(first.Private.KeyId, key.KeyId); Assert.Equal("1", key.Revision);
        Assert.Equal(f.TenantPath + $"/client-connections/{key.ClientConnectionId}", created.Headers.Location!.ToString());
        long repositoryId;
        await using (var db = f.Web.SystemDb())
        {
            var repository = new Corfedo.Data.Entities.Catalog.Repository { TenantId = f.Tenant, CurrentName = "Selected", ForgeOrigin = "https://forge.test",
                ExternalRepositoryId = "selected", CloneUrl = "https://forge.test/selected" };
            db.Repositories.Add(repository); await db.SaveChangesAsync(ct); repositoryId = repository.RepositoryId;
        }
        using var selectedResponse = await f.Post(f.TenantPath + "/api-keys", input with { Label = "Only", RepositorySelection = new()
            { Mode = BrowserRepositorySelectionMode.Only, RepositoryIds = [repositoryId.ToString(System.Globalization.CultureInfo.InvariantCulture)] } }, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.Created, selectedResponse.StatusCode);
        using var listed = await f.Get(f.TenantPath + "/client-connections?kind=ApiKey&actorId=" + session.ActorId);
        var summaries = (await listed.Content.ReadFromJsonAsync<BrowserClientConnectionPage>(Json, ct))!.Connections;
        var allSummary = Assert.Single(summaries, x => x.ClientConnectionId == key.ClientConnectionId);
        Assert.Equal(BrowserClientConnectionKind.ApiKey, allSummary.Kind); Assert.Equal(BrowserClientConnectionActorKind.User, allSummary.ActorKind);
        Assert.Equal(session.ActorId, allSummary.CreatedByActorId); Assert.Equal([key.KeyId], allSummary.KeyIds); Assert.Equal(input.Label, allSummary.Label);
        Assert.Equal(BrowserRepositorySelectionMode.All, allSummary.RepositorySelection.Mode); Assert.Equal(0, allSummary.RepositorySelection.Count);
        var onlySummary = Assert.Single(summaries, x => x.ClientConnectionId != key.ClientConnectionId);
        Assert.Equal(BrowserRepositorySelectionMode.Only, onlySummary.RepositorySelection.Mode); Assert.Equal(1, onlySummary.RepositorySelection.Count);
        using var listJson = JsonDocument.Parse(await listed.Content.ReadAsStringAsync(ct));
        Assert.All(listJson.RootElement.GetProperty("connections").EnumerateArray(), item => Assert.Equal(["count", "mode"],
            item.GetProperty("repositorySelection").EnumerateObject().Select(x => x.Name).Order().ToArray()));
        using (var page = await f.Get(f.TenantPath + "/client-connections?kind=ApiKey&limit=1"))
        {
            var firstPage = (await page.Content.ReadFromJsonAsync<BrowserClientConnectionPage>(Json, ct))!;
            using var after = await f.Get(f.TenantPath + "/client-connections?kind=ApiKey&cursor=" + firstPage.NextCursor);
            Assert.NotEqual(firstPage.Connections[0].ClientConnectionId, Assert.Single((await after.Content.ReadFromJsonAsync<BrowserClientConnectionPage>(Json, ct))!.Connections).ClientConnectionId);
        }
        var replacement = new BrowserApiKeyPublicKeysReplace { RetainKeyIds = [first.Private.KeyId!], AddPublicKeys = [second.Public], ExpectedRevision = key.Revision };
        var rotationPath = f.TenantPath + $"/api-keys/{key.ClientConnectionId}/public-keys";
        using (var csrf = await f.Post(rotationPath, replacement)) Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        using (var unknown = await f.Post(rotationPath, new { replacement.RetainKeyIds, replacement.AddPublicKeys, replacement.ExpectedRevision, extra = true }, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using var rotated = await f.Post(rotationPath, replacement, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        var changed = (await rotated.Content.ReadFromJsonAsync<BrowserApiKeyKeysChanged>(Json, ct))!;
        Assert.Equal(key.ClientConnectionId, changed.ClientConnectionId); Assert.Equal([first.Private.KeyId, second.Private.KeyId], changed.KeyIds); Assert.Equal("2", changed.Revision);
        using (var stale = await f.Post(rotationPath, replacement, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using (var revoked = await f.Post(f.TenantPath + $"/client-connections/{key.ClientConnectionId}/revoke", new { }, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        using (var revokedRotation = await f.Post(rotationPath, replacement with { ExpectedRevision = "3" }, session.AntiforgeryToken))
        {
            Assert.Equal(HttpStatusCode.Conflict, revokedRotation.StatusCode);
            Assert.Equal("conflict", (await revokedRotation.Content.ReadFromJsonAsync<BrowserFailure>(Json, ct))!.Error);
        }
        using var serviceCreated = await f.Post(f.TenantPath + "/service-accounts", new BrowserServiceAccountCreate { Name = "Keys", TenantRoles = [], RepositoryReaderIds = [] }, session.AntiforgeryToken);
        var service = (await serviceCreated.Content.ReadFromJsonAsync<BrowserServiceAccount>(Json, ct))!;
        var serviceInput = new BrowserServiceAccountApiKeyCreate { Label = "Service", Capabilities = input.Capabilities, RepositorySelection = input.RepositorySelection, PublicKey = first.Public };
        var servicePath = f.TenantPath + $"/service-accounts/{service.ActorId}/api-keys";
        using (var csrf = await f.Post(servicePath, serviceInput)) Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        using (var unknown = await f.Post(servicePath, new { serviceInput.Label, serviceInput.Capabilities, serviceInput.RepositorySelection, serviceInput.PublicKey, extra = true }, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using (var serviceKey = await f.Post(servicePath, serviceInput, session.AntiforgeryToken))
        {
            Assert.Equal(HttpStatusCode.Created, serviceKey.StatusCode);
            var serviceBinding = (await serviceKey.Content.ReadFromJsonAsync<BrowserApiKeyCreated>(Json, ct))!; Assert.Equal(service.ActorId, serviceBinding.ActorId); Assert.Null(serviceBinding.ExpiresAt);
        }
        await using (var db = f.Web.SystemDb()) { (await db.Memberships.IgnoreQueryFilters([Corfedo.Data.Context.CorfedoQueryFilters.TenantIsolation]).SingleAsync(x => x.TenantId == f.Tenant && x.ActorId == session.ActorId, ct)).Role = MembershipRole.Member; await db.SaveChangesAsync(ct); }
        using (var denied = await f.Post(servicePath, serviceInput, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var denied = await f.Get(f.TenantPath + $"/api-keys/repository-choices?actorId={service.ActorId}&capabilities=corfedo:repositories:code:read")) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var own = await f.Get(f.TenantPath + "/api-keys/repository-choices?capabilities=corfedo:repositories:code:read")) Assert.Empty((await own.Content.ReadFromJsonAsync<BrowserApiKeyRepositoryPage>(Json, ct))!.Repositories);
        using (var invalid = await f.Get(f.TenantPath + "/api-keys/repository-choices?capabilities=unknown&cursor=x")) Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var check = new BrowserApiKeyRepositoryCheck { Capabilities = ["corfedo:repositories:code:read"], RepositoryIds = ["1"] };
        using (var csrf = await f.Post(f.TenantPath + "/api-keys/repository-check", check)) Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        using (var unavailable = await f.Post(f.TenantPath + "/api-keys/repository-check", check, session.AntiforgeryToken))
            Assert.Equal(["1"], (await unavailable.Content.ReadFromJsonAsync<BrowserApiKeyRepositoryCheckResult>(Json, ct))!.UnavailableRepositoryIds);
        using (var denied = await f.Post(f.TenantPath + "/api-keys/repository-check", check with { ActorId = service.ActorId }, session.AntiforgeryToken))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

}
