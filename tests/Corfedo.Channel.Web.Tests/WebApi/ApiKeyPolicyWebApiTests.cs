using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Web.Tests.WebApi;

[Trait("Category", "Integration")]
public sealed class ApiKeyPolicyWebApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [Fact]
    public async Task Policy_routes_require_sessions_csrf_permissions_strict_bodies_and_map_revisions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await BrowserFixture.CreateAsync(true);
        var path = f.TenantPath + "/api-key-policy";
        var input = new BrowserTenantApiKeyPolicySet { PersonalApiKeys = BrowserTenantApiKeySetting.Disabled,
            PersonalMaxLifetimeDays = 15, ServiceMaxLifetimeDays = 25, ExpectedRevision = "0" };
        using (var anonymous = await f.Get(path)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using (var anonymous = await f.Post(path, input)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await f.LoginAsync(); var session = await f.SessionAsync();
        var memberPath = f.TenantPath + $"/members/{session.ActorId}/api-key-policy";
        var member = new BrowserMemberApiKeyPolicySet { PersonalApiKeys = BrowserPersonalApiKeyOverride.Allowed, ExpectedAccessRevision = "1" };
        foreach (var mutation in new[] { path, memberPath })
        {
            using var csrf = mutation == path ? await f.Post(mutation, input) : await f.Post(mutation, member);
            Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        }
        using (var unknown = await f.Post(path, new { input.PersonalApiKeys, input.ExpectedRevision, extra = true }, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using (var unknown = await f.Post(memberPath, new { member.PersonalApiKeys, member.ExpectedAccessRevision, actorId = Guid.NewGuid() }, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using (var invalid = await f.Post(path, input with { PersonalMaxLifetimeDays = 0 }, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var invalid = await f.Post(memberPath, member with { ExpectedAccessRevision = "-1" }, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var saved = await f.Post(path, input, session.AntiforgeryToken, second: true);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var policy = (await saved.Content.ReadFromJsonAsync<BrowserApiKeyPolicy>(Json, ct))!;
        Assert.Equal("1", policy.Revision); Assert.False(policy.PersonalKeysEnabled); Assert.Equal(input.PersonalApiKeys, policy.PersonalApiKeys);
        Assert.Equal(15, policy.PersonalMaxLifetimeDays); Assert.Equal(25, policy.ServiceMaxLifetimeDays);
        Assert.Equal(TimeSpan.FromDays(15), policy.PersonalDefaultLifetime); Assert.Equal(TimeSpan.FromDays(15), policy.PersonalMaximumLifetime);
        Assert.Equal(TimeSpan.FromDays(25), policy.ServiceMaximumLifetime); Assert.True(policy.InstallationDefaults.Enabled);
        using (var read = await f.Get(path)) Assert.Equal(policy, await read.Content.ReadFromJsonAsync<BrowserApiKeyPolicy>(Json, ct));
        using (var stale = await f.Post(path, input, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var changed = await f.Post(memberPath, member, session.AntiforgeryToken);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var result = (await changed.Content.ReadFromJsonAsync<BrowserMemberApiKeyPolicyChanged>(Json, ct))!;
        Assert.Equal(session.ActorId, result.ActorId); Assert.Equal(member.PersonalApiKeys, result.PersonalApiKeys); Assert.Equal("2", result.AccessRevision);
        using (var stale = await f.Post(memberPath, member, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using (var own = await f.Get(f.TenantPath + "/api-keys/policy")) Assert.True((await own.Content.ReadFromJsonAsync<BrowserPersonalApiKeyPolicy>(Json, ct))!.Enabled);
        using (var listed = await f.Get(f.TenantPath + "/members"))
        {
            var page = (await listed.Content.ReadFromJsonAsync<BrowserMemberPage>(Json, ct))!;
            Assert.Equal("2", page.AccessRevision); Assert.Equal(member.PersonalApiKeys, Assert.Single(page.Members).PersonalApiKeys);
        }
        using (var otherHost = await f.Web.Browser.GetAsync(f.Address(f.Web.First, "/web-api/api-key-policy", "unknown"), ct)) Assert.Equal(HttpStatusCode.NotFound, otherHost.StatusCode);
        await using (var db = f.Web.SystemDb())
        {
            (await db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation]).SingleAsync(x => x.TenantId == f.Tenant && x.ActorId == session.ActorId, ct)).Role = MembershipRole.Member;
            await db.SaveChangesAsync(ct);
        }
        using (var denied = await f.Get(path)) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var denied = await f.Post(path, input with { ExpectedRevision = "1" }, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var denied = await f.Post(memberPath, member with { ExpectedAccessRevision = "2" }, session.AntiforgeryToken)) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await using var check = f.Web.SystemDb();
        Assert.Equal(2, await check.AuditEvents.IgnoreQueryFilters([CorfedoQueryFilters.AuditAccess]).CountAsync(x => x.TenantId == f.Tenant &&
            (x.Action == "oauth.api_key_policy.changed" || x.Action == "oauth.member_api_key_policy.changed"), ct));
    }
}
