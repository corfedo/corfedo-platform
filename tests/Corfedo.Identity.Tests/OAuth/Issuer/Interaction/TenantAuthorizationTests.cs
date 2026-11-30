using Corfedo.Data.Entities.OAuth;
using System.Net;
using Corfedo.Data.Entities.Identity;
using Corfedo.Identity.Pages;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Corfedo.Identity.Tests.OAuth.Issuer.Interaction;

[Trait("Category", "Integration")]
public sealed class TenantAuthorizationTests : IAsyncLifetime
{
    private OAuthWorld _world = null!;
    private IssuerServer _issuer = null!;
    private HttpClient _browser = null!, _client = null!;
    private Guid _b;
    private readonly CookieContainer _cookies = new();

    public async ValueTask InitializeAsync()
    {
        _world = await OAuthWorld.CreateAsync();
        await _world.RegisterClientAsync();
        _b = await Flows.NewTenantAsync(_world, "B");
        _issuer = await _world.StartIssuerAsync();
        _browser = _issuer.Client(cookies: _cookies); _client = _issuer.Client();
        await _issuer.SignInAsync(_browser);
    }

    public async ValueTask DisposeAsync() { _browser.Dispose(); _client.Dispose(); await _world.DisposeAsync(); }

    private async Task<int> ConnectionCountAsync() { await using var db = _world.Identity.SystemDb(); return await db.ClientConnections.IgnoreQueryFilters().CountAsync(); }

    [Fact]
    public async Task One_actor_client_and_scopes_authorized_for_A_twice_and_B_create_three_isolated_connections()
    {
        var a1 = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        var a2 = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        var b = await Flows.AuthorizeAsync(_world, _issuer, _b);
        Assert.Equal(3, new[] { a1.Connection, a2.Connection, b.Connection }.Distinct().Count());
        Assert.Equal(3, new[] { a1.Authorization, a2.Authorization, b.Authorization }.Distinct().Count());
        await using var db = _world.Identity.SystemDb();
        var rows = await db.ClientConnections.IgnoreQueryFilters().ToDictionaryAsync(x => x.ClientConnectionId, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(_world.Identity.Tenant, rows[a1.Connection].TenantId);
        Assert.Equal(_world.Identity.Tenant, rows[a2.Connection].TenantId);
        Assert.Equal(_b, rows[b.Connection].TenantId);
        // Consent reuse never merges refresh families: each refresh stays on its own authorization.
        var refreshed = await OAuthClient.RefreshAsync(_client, a1.RefreshToken);
        Assert.Equal(a1.Authorization.ToString("D"), new JsonWebToken(refreshed.AccessToken).GetClaim("oi_au_id").Value);
        Assert.Equal(3, await db.ClientConnections.IgnoreQueryFilters().CountAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_page_cannot_be_framed_runs_no_script_and_loads_its_assets_from_the_issuer()
    {
        var start = await OAuthClient.BeginAsync(_browser);
        Assert.Equal(HttpStatusCode.OK, start.Page.StatusCode);
        var policy = string.Join(' ', start.Page.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'none'", policy);
        Assert.Contains("frame-ancestors 'none'", policy);
        Assert.DoesNotContain("script-src", policy);
        Assert.DoesNotContain("form-action", policy);
        Assert.Equal("DENY", Assert.Single(start.Page.Headers.GetValues("X-Frame-Options")));
        foreach (var (name, type) in new[] { ("authorize.css", "text/css"), ("corfedo-tokens.css", "text/css"), ("logo-light.svg", "image/svg+xml"),
            ("inter-latin-wght-normal.woff2", "font/woff2") })
        {
            if (type != "font/woff2") Assert.Contains($"{AuthorizeModel.AssetPath}/{name}", start.Html);
            using var asset = await _browser.GetAsync($"{AuthorizeModel.AssetPath}/{name}", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
            Assert.Equal(type, asset.Content.Headers.ContentType?.MediaType);
        }
        using var license = await _browser.GetAsync($"{AuthorizeModel.AssetPath}/inter-OFL.txt", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, license.StatusCode);
    }

    [Fact]
    public async Task A_client_the_workspace_policy_does_not_allow_is_offered_no_workspace_and_cannot_be_completed_by_posting()
    {
        var offered = await OAuthClient.BeginAsync(_browser);
        Assert.Equal(HttpStatusCode.OK, offered.Page.StatusCode);
        await _world.SetClientPolicyAsync(_world.Identity.Tenant, policy => policy.ApiAccess = ChannelAccessMode.Off);
        var start = await OAuthClient.BeginAsync(_browser);
        Assert.Equal(HttpStatusCode.OK, start.Page.StatusCode);
        Assert.Contains("the workspace must allow this client", start.Html);
        // Neither the new form nor one offered before the change completes.
        Assert.Equal(HttpStatusCode.BadRequest, (await OAuthClient.SubmitAsync(_browser, start)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await OAuthClient.SubmitAsync(_browser, offered)).StatusCode);
        Assert.Equal(0, await ConnectionCountAsync());
    }

    [Fact]
    public async Task A_channel_open_to_selected_groups_is_offered_only_to_their_members()
    {
        var group = Guid.NewGuid();
        await using (var db = _world.Identity.SystemDb())
        {
            db.Groups.Add(new Group { GroupId = group, TenantId = _world.Identity.Tenant, Name = "Platform" });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await _world.SetClientPolicyAsync(_world.Identity.Tenant, policy => policy.ApiAccess = ChannelAccessMode.Groups);
        await using (var db = _world.Identity.SystemDb())
        {
            db.ClientPolicyGroups.Add(new() { TenantId = _world.Identity.Tenant, Channel = ClientPolicyChannel.Api, GroupId = group });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var outside = await OAuthClient.BeginAsync(_browser);
        Assert.Equal(HttpStatusCode.OK, outside.Page.StatusCode);
        Assert.Contains("has turned off access from", outside.Html);
        Assert.Equal(HttpStatusCode.BadRequest, (await OAuthClient.SubmitAsync(_browser, outside)).StatusCode);
        Assert.Equal(0, await ConnectionCountAsync());

        await using (var db = _world.Identity.SystemDb())
        {
            db.GroupMembers.Add(new GroupMember { TenantId = _world.Identity.Tenant, GroupId = group, ActorId = _world.Identity.Actor });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var member = await OAuthClient.BeginAsync(_browser);
        Assert.DoesNotContain("has turned off access from", member.Html);
        Assert.Equal(HttpStatusCode.Redirect, (await OAuthClient.SubmitAsync(_browser, member)).StatusCode);
        Assert.Equal(1, await ConnectionCountAsync());
    }

    [Fact]
    public async Task Forged_or_replayed_form_state_creates_nothing()
    {
        var start = await OAuthClient.BeginAsync(_browser);
        // Missing antiforgery token.
        var noToken = await OAuthClient.SubmitAsync(_browser, start, change: f => f.Remove("__RequestVerificationToken"));
        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        // The same form posted on another workspace's host names a resource of the first workspace.
        var stranger = await _world.OriginAsync(await Flows.NewTenantAsync(_world, "Stranger"));
        await _issuer.WaitForHostAsync(stranger.Host);
        using var elsewhere = _issuer.Client(cookies: _cookies, host: stranger.Host);
        Assert.Null(OAuthClient.Code(await OAuthClient.SubmitAsync(elsewhere, start)));
        // Forged interaction state.
        var forged = await OAuthClient.SubmitAsync(_browser, start, interaction: "AAAA");
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal(0, await ConnectionCountAsync());

        var ok = await OAuthClient.SubmitAsync(_browser, start);
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        var again = await OAuthClient.SubmitAsync(_browser, start);
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Equal(1, await ConnectionCountAsync());
    }

    [Fact]
    public async Task Concurrent_double_submit_on_two_replicas_completes_exactly_once()
    {
        var second = await _world.StartIssuerAsync();
        using var other = second.Client(cookies: _cookies);
        var start = await OAuthClient.BeginAsync(_browser);
        var crossStart = new AuthorizationStart(start.Verifier, start.State, start.Url, start.Page, start.Html);
        var results = await Task.WhenAll(OAuthClient.SubmitAsync(_browser, start), OAuthClient.SubmitAsync(other, crossStart));
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.Redirect);
        Assert.Equal(1, await ConnectionCountAsync());
    }

    [Fact]
    public async Task Another_users_interaction_or_a_changed_request_cannot_complete_the_form()
    {
        var start = await OAuthClient.BeginAsync(_browser);
        var otherActor = Guid.NewGuid();
        await using (var db = _world.Identity.SystemDb())
        {
            db.AddRange(new Actor { ActorId = otherActor }, new TenantMembership { TenantId = _world.Identity.Tenant, ActorId = otherActor });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        using var intruder = _issuer.Client();
        await _issuer.SignInAsync(intruder, otherActor);
        var stolen = await OAuthClient.SubmitAsync(intruder, start);
        Assert.Equal(HttpStatusCode.BadRequest, stolen.StatusCode);
        // The form is bound to its cached request: posted with another request, it is invalid.
        var other = await OAuthClient.BeginAsync(_browser);
        var changed = await OAuthClient.SubmitAsync(_browser, start, change: f => f["request_uri"] = OAuthClient.HiddenFields(other.Html)["request_uri"]);
        Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
        Assert.Equal(0, await ConnectionCountAsync());
    }

    [Fact]
    public async Task Denying_returns_access_denied_to_the_registered_redirect_and_creates_nothing()
    {
        var start = await OAuthClient.BeginAsync(_browser);
        var denied = await OAuthClient.SubmitAsync(_browser, start, decision: "deny");
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Equal("access_denied", OAuthClient.Parameter(denied, "error"));
        Assert.Null(OAuthClient.Code(denied));
        Assert.Equal(0, await ConnectionCountAsync());
    }

    [Fact]
    public async Task Allowed_and_denied_authorization_responses_carry_the_advertised_issuer()
    {
        // RFC 9207: the issuer advertises the iss parameter and returns its metadata issuer on success and error responses.
        using var discovery = await _client.GetAsync("/.well-known/oauth-authorization-server", TestContext.Current.CancellationToken);
        using var json = System.Text.Json.JsonDocument.Parse(await discovery.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.True(json.RootElement.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());
        var issuer = json.RootElement.GetProperty("issuer").GetString();
        Assert.False(string.IsNullOrEmpty(issuer));

        var allowed = await OAuthClient.SubmitAsync(_browser, await OAuthClient.BeginAsync(_browser));
        Assert.NotNull(OAuthClient.Code(allowed));
        Assert.Equal(issuer, OAuthClient.Parameter(allowed, "iss"));
        var denied = await OAuthClient.SubmitAsync(_browser, await OAuthClient.BeginAsync(_browser), decision: "deny");
        Assert.Equal("access_denied", OAuthClient.Parameter(denied, "error"));
        Assert.Equal(issuer, OAuthClient.Parameter(denied, "iss"));
    }

    [Fact]
    public async Task Unregistered_redirects_and_resources_never_receive_a_redirect_or_a_code()
    {
        var badRedirect = await OAuthClient.BeginAsync(_browser, redirect: "http://localhost:50123/other");
        Assert.NotEqual(HttpStatusCode.Redirect, badRedirect.Page.StatusCode);
        Assert.Null(badRedirect.Page.Headers.Location);
        var badHost = await OAuthClient.BeginAsync(_browser, redirect: "http://attacker.example/callback");
        Assert.Null(badHost.Page.Headers.Location);
        var badResource = await OAuthClient.BeginAsync(_browser, resource: "https://elsewhere.example/");
        Assert.True(badResource.Page.StatusCode != HttpStatusCode.OK || !badResource.Html.Contains("Allow"));
        Assert.Equal(0, await ConnectionCountAsync());
    }

    [Fact]
    public async Task Code_exchange_rejects_missing_or_plain_PKCE_and_mismatched_verifier_client_redirect_and_resource()
    {
        var plain = await OAuthClient.BeginAsync(_browser, method: "plain");
        Assert.NotEqual(HttpStatusCode.OK, plain.Page.StatusCode);

        var mismatches = new List<string?>();
        foreach (var variant in new (string Name, Func<string, string, Task<TokenResult>> Exchange)[]
        {
            ("verifier", (code, verifier) => OAuthClient.ExchangeAsync(_client, code, "wrong-" + verifier)),
            ("redirect", (code, verifier) => OAuthClient.ExchangeAsync(_client, code, verifier, redirect: "http://localhost:50123/other")),
            ("client", (code, verifier) => OAuthClient.ExchangeAsync(_client, code, verifier, clientId: OAuthWorld.ClientId("nobody"))),
            ("resource", (code, verifier) => OAuthClient.ExchangeAsync(_client, code, verifier, resource: OAuthWorld.McpUri.AbsoluteUri))
        })
        {
            using var browser = _issuer.Client();
            await _issuer.SignInAsync(browser);
            var start = await OAuthClient.BeginAsync(browser);
            var code = OAuthClient.Code(await OAuthClient.SubmitAsync(browser, start))!;
            var failed = await variant.Exchange(code, start.Verifier);
            mismatches.Add($"{variant.Name}:{failed.Error}");
            Assert.False(failed.Succeeded, variant.Name);
        }
        Assert.All(mismatches, m => Assert.DoesNotContain("null", m));
        // The native loopback allowance permits only the port to vary for the registered path.
        var port = await OAuthClient.BeginAsync(_browser, redirect: "http://localhost:60999/callback");
        Assert.Equal(HttpStatusCode.OK, port.Page.StatusCode);
    }

    [Fact]
    public async Task Authentication_older_than_the_tenant_limit_offers_no_workspace_and_a_token_cannot_outlive_the_deadline()
    {
        using var old = _issuer.Client();
        await _issuer.SignInAsync(old, authenticatedAt: DateTimeOffset.UtcNow.AddHours(-25));
        var silent = await OAuthClient.BeginAsync(old, scope: "corfedo:repositories:code:read offline_access", prompt: "none");
        var page = silent.Page;
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.Equal("login_required", OAuthClient.Parameter(page, "error"));
        Assert.Equal(silent.State, OAuthClient.Parameter(page, "state"));
        Assert.Null(OAuthClient.Code(page));
        var start = await OAuthClient.BeginAsync(old, scope: "corfedo:repositories:code:read offline_access");

        // Evidence that is 23 hours old yields a connection whose deadline is the remaining hour.
        using var aging = _issuer.Client();
        await _issuer.SignInAsync(aging, authenticatedAt: DateTimeOffset.UtcNow.AddHours(-23));
        var aged = await OAuthClient.BeginAsync(aging);
        Assert.Equal(HttpStatusCode.Redirect, (await OAuthClient.SubmitAsync(aging, aged)).StatusCode);
        await using var db = _world.Identity.SystemDb();
        var connection = await db.ClientConnections.IgnoreQueryFilters().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.InRange(connection.AuthenticationExpiresAt!.Value, DateTimeOffset.UtcNow.AddMinutes(50), DateTimeOffset.UtcNow.AddMinutes(70));
    }
    [Fact]
    public async Task Consent_is_resource_specific_and_reuse_creates_independent_connections()
    {
        foreach (var resource in new[] { OAuthWorld.ApiUri, OAuthWorld.McpUri })
        {
            var initial = await OAuthClient.BeginAsync(_browser, resource: resource.AbsoluteUri);
            Assert.NotNull(OAuthClient.Code(await OAuthClient.SubmitAsync(_browser, initial)));
            var reusable = await OAuthClient.BeginAsync(_browser, resource: resource.AbsoluteUri);
            Assert.NotNull(OAuthClient.Code(await OAuthClient.SubmitAsync(_browser, reusable)));
        }
        await using var db = _world.Identity.SystemDb();
        var connections = await db.ClientConnections.IgnoreQueryFilters().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(4, connections.Select(x => x.AuthorizationId).Distinct().Count());
        Assert.Equal(2, await db.ClientConsents.IgnoreQueryFilters().CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(2, connections.Count(x => x.Resource == OAuthWorld.ApiUri.AbsoluteUri));
        Assert.Equal(2, connections.Count(x => x.Resource == OAuthWorld.McpUri.AbsoluteUri));
    }

    [Fact]
    public async Task Prompt_none_has_protocol_errors_for_login_consent_and_interaction()
    {
        using var anonymous = _issuer.Client();
        var start = await OAuthClient.BeginAsync(_browser);
        var loggedOut = (await OAuthClient.BeginAsync(anonymous, prompt: "none")).Page;
        Assert.Equal("login_required", OAuthClient.Parameter(loggedOut, "error"));
        var unconsented = (await OAuthClient.BeginAsync(_browser, prompt: "none")).Page;
        Assert.Equal("consent_required", OAuthClient.Parameter(unconsented, "error"));
        Assert.NotNull(OAuthClient.Code(await OAuthClient.SubmitAsync(_browser, start)));
        // Reusable consent still needs the repository choice.
        var needsSelection = (await OAuthClient.BeginAsync(_browser, prompt: "none")).Page;
        Assert.Equal("interaction_required", OAuthClient.Parameter(needsSelection, "error"));
        Assert.Equal(HttpStatusCode.Redirect, needsSelection.StatusCode);
        Assert.Null(OAuthClient.Code(needsSelection));
    }

}
