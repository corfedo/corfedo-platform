using Corfedo.Data.Entities.OAuth;
using Corfedo.Contracts.Authorization;
using System.Net;
using System.Net.Http.Json;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Testing.Hosting.Search.SearchWorld;

namespace Corfedo.Identity.Tests.OAuth.Validation;

[Trait("Category", "Integration")]
public sealed class ClientAdmissionTests(Xunit.ITestOutputHelper output)
{

    private static SearchCodeRequest Search(string? continuation = null) => new()
    { Query = "needle", Options = new() { PageSize = 1 }, Continuation = continuation };

    private static async Task<(OAuthWorld World, IssuerServer Issuer)> IssuerAsync(CallFixture f)
    {
        var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        await world.RegisterClientAsync();
        await world.RegisterClientAsync("mcp-native");
        return (world, await world.StartIssuerAsync());
    }

    private static void Map(WebApplication app, CallFixture f, bool remote)
    {
        foreach (var (path, channel) in new[] { ("/api", InvocationChannel.Api), ("/mcp", InvocationChannel.Mcp) })
        {
            var group = app.MapGroup(path).WithMetadata(new ChannelAdmission { Channel = channel });
            group.MapGet("/protected", (HttpContext http) => http.Features.Get<InvocationAuthority>()!);
            group.MapGet("/search", async (HttpContext http, CancellationToken ct) => (await f.Serving.Forge.Search(remote, channel)
                .InvokeAsync(Search(http.Request.Query["continuation"].FirstOrDefault()), http.Features.Get<InvocationAuthority>()!, ct)).Page);
        }
    }

    private static async Task<InvocationAuthority> CallerAsync(ApiServer api, string access, string path = "/api/protected", DpopKey? proof = null)
    {
        using var client = proof?.Client(api, access) ?? api.Client(host: OAuthClient.Host(access));
        if (proof is null) client.DefaultRequestHeaders.Authorization = new("Bearer", access);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("corfedo-test/1.0");
        using var response = await client.GetAsync(path);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var caller = (await response.Content.ReadFromJsonAsync<InvocationAuthority>())!;
        // Admission records the request origin ingress assigned: the returned correlation, the user agent and the connection address.
        Assert.Equal(response.Headers.GetValues("X-Correlation-ID").Single(), caller.Provenance.CorrelationId.ToString("D"));
        Assert.Equal("corfedo-test/1.0", caller.Provenance.UserAgent);
        Assert.NotNull(caller.Provenance.NetworkAddress);
        return caller;
    }

    [Fact]
    public async Task Issued_credentials_reach_production_search_and_refresh_preserves_cursor_without_browser_dependency()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        var setup = await IssuerAsync(f); await using var world = setup.World;
        var first = await Flows.AuthorizeAsync(world, setup.Issuer, world.Identity.Tenant);
        var independent = await Flows.AuthorizeAsync(world, setup.Issuer, world.Identity.Tenant);
        var foreign = await Flows.AuthorizeAsync(world, setup.Issuer, world.Identity.OtherTenant);
        var ingress = new DatabaseCommandCapture(); ingress.ScopeToRequests(); // Periodic jobs of the combined host are background work.
        var api = await world.StartApiAsync(combined: true, map: app => Map(app, f, true), overrides: builder => builder.InterceptProductDatabase(ingress));
        var caller = await CallerAsync(api, first.AccessToken);
        Assert.Equal(first.Connection, caller.ContinuityId);
        Assert.Equal(RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead, caller.Permissions.Repository);
        Assert.Equal(TenantPermissions.None, caller.Permissions.Tenant);
        Assert.Equal(first.Connection, caller.Provenance.CredentialReference);
        await SearchWorld.WarmAsync(f);
        await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(), caller, TestContext.Current.CancellationToken);
        ingress.Reset(); f.Commands.Reset();
        using var client = api.Client(); client.DefaultRequestHeaders.Authorization = new("Bearer", first.AccessToken);
        using var response = await client.GetAsync("/api/search", TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var page = (await response.Content.ReadFromJsonAsync<CodeSearchPage>(cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Single(page.Results); Assert.NotNull(page.Continuation); SearchWorld.AssertWarm(f);
        output.WriteLine($"Warm HTTP search: ingress SQL={ingress.Commands.Count}, Gateway SQL={f.Commands.Commands.Count}, Gateway transactions={f.Commands.TransactionStarts}");
        Assert.Empty(ingress.Commands); // Warm admission reads connection state from memory.
        var tokens = f.Serving.Forge.ReadServices(caller).GetRequiredService<GatewayContinuationTokens>();
        var position = tokens.Validate(page.Continuation!, DateTimeOffset.UtcNow);
        var other = await CallerAsync(api, independent.AccessToken);
        var foreignCaller = await CallerAsync(api, foreign.AccessToken);
        var names = await f.Serving.Forge.Gateway(true, InvocationChannel.Api).InvokeAsync(new LookupScopeNamesRequest { Prefix = "", Target = Corfedo.Contracts.Search.ScopeNameTarget.Repositories }, foreignCaller, TestContext.Current.CancellationToken);
        Assert.Empty(names.Matches);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(true, InvocationChannel.Api)
            .InvokeAsync(Search(page.Continuation), foreignCaller, TestContext.Current.CancellationToken).AsTask())).Code);
        // The connection's repository selection matches nothing in another tenant.
        var crossTenant = (await f.Serving.Forge.Search(true, InvocationChannel.Api)
            .InvokeAsync(Search(), caller with { TenantId = world.Identity.OtherTenant }, TestContext.Current.CancellationToken)).Page;
        Assert.Empty(crossTenant.Results); Assert.Equal(0, crossTenant.Scope!.IncludedCount);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(true, InvocationChannel.Api)
            .InvokeAsync(Search(page.Continuation), other, TestContext.Current.CancellationToken).AsTask())).Code);
        var narrow = caller with { Permissions = new() { Repository = RepositoryPermissions.MetadataRead } };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(), narrow, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(true, InvocationChannel.Api)
            .InvokeAsync(new SearchCodeRequest { Query = "needle" }, caller with { Provenance = caller.Provenance with { Channel = InvocationChannel.Mcp, Origin = InvocationChannel.Mcp } },
                TestContext.Current.CancellationToken).AsTask())).Code);
        await using (var db = world.Identity.SystemDb())
        {
            foreach (var session in await db.AuthenticationSessions.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)) session.RevokedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        using var refreshClient = setup.Issuer.Client();
        var refreshed = await OAuthClient.RefreshAsync(refreshClient, first.RefreshToken, scope: "corfedo:repositories:code:read");
        Assert.True(refreshed.Succeeded, refreshed.Error);
        var renewed = await CallerAsync(api, refreshed.AccessToken!);
        Assert.Equal(first.Connection, renewed.ContinuityId);
        Assert.NotEqual(first.AccessToken, refreshed.AccessToken);
        Assert.Equal(caller.Permissions, renewed.Permissions);
        var preserved = tokens.Validate(page.Continuation!, DateTimeOffset.UtcNow);
        Assert.Equal(position.ExpiresAt, preserved.ExpiresAt);
        var next = (await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(page.Continuation), renewed, TestContext.Current.CancellationToken)).Page;
        Assert.Single(next.Results); Assert.NotEqual(Assert.IsType<CodeFileSearchResult>(page.Results[0]).ContentMatch!.Ranges[0].Start, Assert.IsType<CodeFileSearchResult>(next.Results[0]).ContentMatch!.Ranges[0].Start);
        await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(page.Continuation), renewed, TestContext.Current.CancellationToken);
        f.Commands.Reset();
        await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(page.Continuation), renewed, TestContext.Current.CancellationToken); SearchWorld.AssertWarm(f);
        var expired = SearchWorld.Expire(f, page.Continuation!, renewed);
        Assert.Equal(FailureCode.ContinuationExpired, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(true, InvocationChannel.Api)
            .InvokeAsync(Search(expired), renewed, TestContext.Current.CancellationToken).AsTask())).Code);
        await world.RevokeConnectionAsync(first.Connection);
        var seen = f.Serving.Forge.GatewayServices.GetRequiredService<RecordingSubscriber>();
        await Eventual.UntilAsync(() => Task.FromResult(seen.Rows.Any(x => x.Kind == ChangeKind.ClientConnection
            && x.Key == first.Connection.ToString("D") && x.Revision >= 4)), "revocation of the refreshed connection");
        Assert.Single(((await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(page.Continuation), renewed, TestContext.Current.CancellationToken)).Page).Results);
        await api.WaitForFeedAsync();
        using var rejected = await client.GetAsync("/api/protected", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Single(((await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(), other, TestContext.Current.CancellationToken)).Page).Results);
        Assert.Empty((await f.Serving.Forge.Gateway(true, InvocationChannel.Api).InvokeAsync(new LookupScopeNamesRequest { Prefix = "", Target = Corfedo.Contracts.Search.ScopeNameTarget.Repositories }, foreignCaller, TestContext.Current.CancellationToken)).Matches);
    }

    [Fact]
    public async Task Combined_surfaces_accept_only_their_resource_and_reject_non_bearer_and_invalid_tokens()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        var setup = await IssuerAsync(f); await using var world = setup.World;
        var apiToken = await Flows.AuthorizeAsync(world, setup.Issuer, world.Identity.Tenant);
        var mcpToken = await Flows.AuthorizeAsync(world, setup.Issuer, world.Identity.Tenant, resource: OAuthWorld.McpUri.AbsoluteUri, clientId: OAuthWorld.ClientId("mcp-native"));
        var api = await world.StartApiAsync(combined: true, map: app => Map(app, f, false));
        string SignedJwt(string issuer, DateTime expires)
        {
            var source = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(apiToken.AccessToken);
            return new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().CreateToken(new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
            {
                Issuer = issuer,
                Audience = OAuthWorld.ApiUri.AbsoluteUri, TokenType = "at+jwt",
                IssuedAt = expires.AddMinutes(-10), NotBefore = expires.AddMinutes(-10),
                Expires = expires,
                Claims = source.Claims.Where(x => x.Type is not ("iss" or "aud" or "iat" or "exp" or "nbf"))
                    .GroupBy(x => x.Type).ToDictionary(x => x.Key, x => (object)(x.Count() == 1 ? x.First().Value : x.Select(c => c.Value).ToArray())),
                SigningCredentials = new(world.SigningKey, Microsoft.IdentityModel.Tokens.SecurityAlgorithms.RsaSha256)
            });
        }
        Assert.Equal(InvocationChannel.Api, (await CallerAsync(api, apiToken.AccessToken)).Provenance.Channel);
        var mcpCaller = await CallerAsync(api, mcpToken.AccessToken, "/mcp/protected");
        Assert.Equal(InvocationChannel.Mcp, mcpCaller.Provenance.Channel);
        await SearchWorld.WarmAsync(f);
        Assert.Single(((await f.Serving.Forge.Search(false, InvocationChannel.Mcp).InvokeAsync(Search(), mcpCaller, TestContext.Current.CancellationToken)).Page).Results);
        Assert.Single(((await f.Serving.Forge.Search(true, InvocationChannel.Mcp).InvokeAsync(Search(), mcpCaller, TestContext.Current.CancellationToken)).Page).Results);
        // Lifetime comes from the signed token: the same claims signed by the issuer key are admitted until they expire.
        Assert.Equal(apiToken.Connection, (await CallerAsync(api, SignedJwt(OAuthWorld.IssuerUri.AbsoluteUri, DateTime.UtcNow.AddMinutes(5)))).ContinuityId);
        var expired = SignedJwt(OAuthWorld.IssuerUri.AbsoluteUri, DateTime.UtcNow.AddMinutes(-10));
        foreach (var (token, path) in new[] { (apiToken.AccessToken, "/mcp/protected"), (mcpToken.AccessToken, "/api/protected"), ("upstream-token", "/api/protected"), (apiToken.AccessToken + "x", "/api/protected"), (SignedJwt("https://wrong-issuer.test/", DateTime.UtcNow.AddMinutes(5)), "/api/protected"), (expired, "/api/protected") })
        {
            using var client = api.Client(); client.DefaultRequestHeaders.Authorization = new("Bearer", token);
            using var refused = await client.GetAsync(path, TestContext.Current.CancellationToken);
            Assert.True(refused.StatusCode == HttpStatusCode.Unauthorized, $"Rejected input on {path}: {refused.StatusCode}");
            Assert.Contains("Bearer", refused.Headers.WwwAuthenticate.ToString());
            Assert.Contains("invalid_token", refused.Headers.WwwAuthenticate.ToString());
        }
        var cookies = new CookieContainer();
        using var browser = setup.Issuer.Client(cookies: cookies);
        await setup.Issuer.SignInAsync(browser);
        // The browser's session cookie, which the issuer set over its browser HTTPS listener, sent to the API over HTTPS behind the proxy.
        var session = cookies.GetCookieHeader(setup.Issuer.BrowserAddress!);
        Assert.NotEmpty(session);
        using var proxied = api.Client();
        using var browserRequest = new HttpRequestMessage(HttpMethod.Get, "/api/protected");
        browserRequest.Headers.Add("Cookie", session);
        using var cookieRejected = await proxied.SendAsync(browserRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, cookieRejected.StatusCode);
        using var anonymous = api.Client();
        anonymous.DefaultRequestHeaders.Add("Mcp-Session-Id", mcpToken.Connection.ToString());
        anonymous.DefaultRequestHeaders.Add("Cookie", "corfedo=browser-session");
        using var missing = await anonymous.GetAsync("/api/protected", TestContext.Current.CancellationToken); Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
    }
    [Theory]
    [InlineData("connection")]
    [InlineData("authorization")]
    [InlineData("client-policy")]
    [InlineData("membership")]
    [InlineData("actor")]
    [InlineData("policy")]
    [InlineData("upstream")]
    public async Task Product_changes_block_delivery_and_credential_changes_block_next_admission(string change)
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        var setup = await IssuerAsync(f); await using var world = setup.World;
        var issued = await Flows.AuthorizeAsync(world, setup.Issuer, world.Identity.Tenant);
        var api = await world.StartApiAsync(combined: true, map: app => Map(app, f, true));
        var caller = await CallerAsync(api, issued.AccessToken);
        await using var second = await AccessTransport.StartAsync(world.Identity, TestOperations.Register, channel: InvocationChannel.Api);
        var lookup = new Corfedo.Contracts.Search.LookupScopeNamesRequest { Prefix = "", Target = Corfedo.Contracts.Search.ScopeNameTarget.Repositories };
        Assert.NotEmpty((await second.LocalCatalog.InvokeAsync(lookup, caller, TestContext.Current.CancellationToken)).Matches);
        await SearchWorld.WarmAsync(f);
        await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(), caller, TestContext.Current.CancellationToken);
        var seen = f.Serving.Forge.GatewayServices.GetRequiredService<RecordingSubscriber>();
        var seenSecond = second.Services.GetRequiredService<RecordingSubscriber>();
        var original = f.First.OnCall!;
        f.First.OnCall = f.Second.OnCall = async (request, context) =>
        {
            try
            {
                var before = seen.Rows.Count; var beforeSecond = seenSecond.Rows.Count;
                var started = System.Diagnostics.Stopwatch.StartNew();
                if (change == "connection") await world.RevokeConnectionAsync(issued.Connection);
                else
                {
                    await using var db = world.Identity.SystemDb();
                    var kind = ChangeKind.TenantAccess; Guid? key = null; Guid? tenant = world.Identity.Tenant;
                    switch (change)
                    {
                        case "authorization":
                            (await db.Set<OpenIddict.EntityFrameworkCore.Models.OpenIddictEntityFrameworkCoreAuthorization<Guid>>()
                                .SingleAsync(x => x.Id == issued.Authorization)).Status = "revoked";
                            kind = ChangeKind.ClientConnection; key = issued.Connection; break;
                        case "membership":
                            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.ActorId == world.Identity.Actor && x.TenantId == world.Identity.Tenant)).State = MembershipState.Suspended; break;
                        case "actor":
                            (await db.Actors.SingleAsync(x => x.ActorId == world.Identity.Actor)).State = ActorState.Disabled;
                            kind = ChangeKind.ActorSecurity; tenant = null; key = world.Identity.Actor; break;
                        case "policy":
                            db.ClientPolicies.Add(new() { TenantId = world.Identity.Tenant, RequiredAuthenticationContextClass = "stronger" }); break;
                        case "client-policy":
                            db.ClientPolicies.Add(new() { TenantId = world.Identity.Tenant, ApiAccess = ChannelAccessMode.Off }); break;
                        case "upstream":
                            (await db.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == world.Identity.Connection)).State = SignInConnectionState.Disabled;
                            kind = ChangeKind.ConnectionConfiguration; tenant = world.Identity.Tenant; key = world.Identity.Connection; break;
                    }
                    ChangeFeed.Record(db, kind, tenant, key?.ToString("D"), 9876);
                    await db.SaveChangesAsync();
                }
                bool Applied(RecordingSubscriber subscriber, int after) => subscriber.Rows.Skip(after).Any(row => change switch
                {
                    "connection" => row.Kind == ChangeKind.ClientConnection && row.Key == issued.Connection.ToString("D") && row.Revision >= 3,
                    _ => row.Revision == 9876
                });
                await Eventual.UntilAsync(() => Task.FromResult(Applied(seen, before) && Applied(seenSecond, beforeSecond)), "committed invalidation on both Gateway listeners");
                Assert.True(started.Elapsed < TimeSpan.FromSeconds(10));
                return await original(request, context);
            }
            catch (Exception error) { output.WriteLine($"Mutation callback failed: {error.GetType().Name}: {error.Message}"); throw; }
        };
        if (change is "membership" or "actor")
        {
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(), caller, TestContext.Current.CancellationToken).AsTask())).Code);
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => second.RemoteCatalog.InvokeAsync(lookup, caller, TestContext.Current.CancellationToken).AsTask())).Code);
        }
        else
        {
            Assert.Single(((await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(), caller, TestContext.Current.CancellationToken)).Page).Results);
            Assert.NotEmpty((await second.RemoteCatalog.InvokeAsync(lookup, caller, TestContext.Current.CancellationToken)).Matches);
        }
        await api.WaitForFeedAsync();
        using var client = api.Client(); client.DefaultRequestHeaders.Authorization = new("Bearer", issued.AccessToken);
        using var admitted = await client.GetAsync("/api/protected", TestContext.Current.CancellationToken);
        // Channel admission does not evaluate actor or membership state; the Gateway denies delivery above.
        Assert.Equal(change switch { "membership" or "actor" => HttpStatusCode.OK, "connection" or "authorization" => HttpStatusCode.Unauthorized,
            _ => HttpStatusCode.Forbidden }, admitted.StatusCode);
    }

    [Fact]
    public async Task Stale_gateway_feed_and_unavailable_ingress_fail_closed_and_recover()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        var setup = await IssuerAsync(f); await using var world = setup.World;
        var issued = await Flows.AuthorizeAsync(world, setup.Issuer, world.Identity.Tenant);
        await using var ingressFault = new PostgresTcpFault(world.ValidationConnection);
        await using var gatewayFault = new PostgresTcpFault(await world.Database.CreateRuntimeConnectionAsync());
        await using var gateway = await AccessTransport.StartAsync(world.Identity, TestOperations.Register, connectionOverride: gatewayFault.ConnectionString,
            channel: InvocationChannel.Api, configuration: new Dictionary<string, string?> { ["ChangeFeed:PollInterval"] = "00:00:00.100", ["ChangeFeed:Staleness"] = "00:00:01" });
        var api = await world.StartApiAsync(connection: ingressFault.ConnectionString,
            configuration: new Dictionary<string, string?> { ["ChangeFeed:PollInterval"] = "00:00:00.100", ["ChangeFeed:Staleness"] = "00:00:01" },
            overrides: builder => builder.ReplaceGateway(PlatformRole.Api, gateway.RemoteCatalog), map: app =>
        {
            var group = app.MapGroup("/api").WithMetadata(new ChannelAdmission { Channel = InvocationChannel.Api });
            group.MapGet("/protected", (HttpContext http) => http.Features.Get<InvocationAuthority>()!);
        });
        var caller = await CallerAsync(api, issued.AccessToken);
        using var client = api.Client(); client.DefaultRequestHeaders.Authorization = new("Bearer", issued.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/v1/scope/lookup", new Corfedo.Channel.Api.LookupScopeNames(), Corfedo.Channel.Api.ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        // Admission fails closed once the resource server's own feed is stale.
        var ingressClock = api.Services.GetRequiredService<ChangeFeedClock>();
        ingressFault.Cut();
        await Eventual.UntilAsync(() => Task.FromResult(!ingressClock.IsFresh), "stale resource server feed");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/protected", TestContext.Current.CancellationToken)).StatusCode);
        ingressFault.Restore();
        await Eventual.UntilAsync(() => Task.FromResult(ingressClock.IsFresh), "recovered resource server feed");
        Assert.Equal(issued.Connection, (await CallerAsync(api, issued.AccessToken)).ContinuityId);
        gatewayFault.Cut();
        var clock = gateway.Services.GetRequiredService<ChangeFeedClock>();
        await Eventual.UntilAsync(() => Task.FromResult(!clock.IsFresh), "stale public Gateway feed");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsJsonAsync("/api/v1/scope/lookup", new Corfedo.Channel.Api.LookupScopeNames(), Corfedo.Channel.Api.ApiJson.Options, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        await world.RevokeConnectionAsync(issued.Connection); // The listener cannot receive the committed notification.
        gatewayFault.Restore();
        await Eventual.UntilAsync(() => Task.FromResult(clock.IsFresh), "recovered public Gateway feed");
        Assert.NotEmpty((await gateway.RemoteCatalog
            .InvokeAsync(new LookupScopeNamesRequest { Prefix = "", Target = Corfedo.Contracts.Search.ScopeNameTarget.Repositories }, caller, TestContext.Current.CancellationToken)).Matches);
        await api.WaitForFeedAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/protected", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Independent_connections_share_the_existing_actor_capacity()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture(),
            limits: new() { ActivePerActor = 1, QueuedPerActor = 0 });
        var setup = await IssuerAsync(f); await using var world = setup.World;
        var first = await Flows.AuthorizeAsync(world, setup.Issuer, world.Identity.Tenant);
        var independent = await Flows.AuthorizeAsync(world, setup.Issuer, world.Identity.Tenant);
        var api = await world.StartApiAsync(map: app => Map(app, f, true));
        var caller = await CallerAsync(api, first.AccessToken);
        var other = await CallerAsync(api, independent.AccessToken);
        Assert.NotEqual(caller.ContinuityId, other.ContinuityId);
        await SearchWorld.WarmAsync(f);
        await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(), caller, TestContext.Current.CancellationToken);
        await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(), other, TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = f.First.OnCall!;
        f.First.OnCall = f.Second.OnCall = async (request, context) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(context.CancellationToken);
            return await original(request, context);
        };
        var pending = f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(), caller, TestContext.Current.CancellationToken).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(FailureCode.ResourceExhausted, (await Assert.ThrowsAsync<OperationFailure>(() =>
                f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(), other, TestContext.Current.CancellationToken).AsTask())).Code);
        }
        finally { release.TrySetResult(); await pending; }
        Assert.Single(((await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(), other, TestContext.Current.CancellationToken)).Page).Results);
    }

    [Fact]
    public async Task Api_key_uses_current_repository_grants_and_a_stable_connection_across_issuance()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        using var key = new ApiKeySigningKey();
        using var proof = new DpopKey();
        var provisioned = await ApiKeyWorld.CreateAsync(world, "Current grants", world.Identity.Tenant, key);
        var issuer = await world.StartIssuerAsync();
        using var client = issuer.Client();
        var issued = await OAuthClient.AssertionAsync(client, provisioned.ClientId, key.Assertion(provisioned.ClientId), proofKey: proof); Assert.True(issued.Succeeded, issued.Error);
        var api = await world.StartApiAsync(combined: true, map: app => Map(app, f, true));
        var caller = await CallerAsync(api, issued.AccessToken!, proof: proof);
        Assert.Equal(provisioned.ActorId, caller.ActorId);
        Assert.Equal(provisioned.ClientConnectionId, caller.ContinuityId);
        await SearchWorld.WarmAsync(f);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
            f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(), caller, TestContext.Current.CancellationToken).AsTask())).Code);
        await using (var db = world.Identity.TenantDb())
        {
            db.RepositoryActorGrants.Add(new() { TenantId = world.Identity.Tenant, ActorId = provisioned.ActorId,
                RepositoryId = f.Serving.RepositoryId, Role = RepositoryRole.Reader });
            var access = await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); access.Revision++;
            ChangeFeed.Record(db, ChangeKind.TenantAccess, world.Identity.Tenant, (string?)null, access.Revision);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var seen = f.Serving.Forge.GatewayServices.GetRequiredService<RecordingSubscriber>();
        await Eventual.UntilAsync(() => Task.FromResult(seen.Rows.Any(x => x.Kind == ChangeKind.TenantAccess && x.TenantId == world.Identity.Tenant && x.Revision >= 2)), "repository grant addition at Gateway");
        var page = (await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(), caller, TestContext.Current.CancellationToken)).Page;
        Assert.Single(page.Results); Assert.NotNull(page.Continuation);
        var nextToken = await OAuthClient.AssertionAsync(client, provisioned.ClientId, key.Assertion(provisioned.ClientId), proofKey: proof); Assert.True(nextToken.Succeeded, nextToken.Error);
        Assert.Null(nextToken.RefreshToken);
        var renewed = await CallerAsync(api, nextToken.AccessToken!, proof: proof);
        Assert.Equal(caller.ContinuityId, renewed.ContinuityId);
        var next = (await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(page.Continuation), renewed, TestContext.Current.CancellationToken)).Page;
        Assert.Single(next.Results); Assert.NotEqual(Assert.IsType<CodeFileSearchResult>(page.Results[0]).ContentMatch!.Ranges[0].Start, Assert.IsType<CodeFileSearchResult>(next.Results[0]).ContentMatch!.Ranges[0].Start);
        f.Commands.Reset();
        await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(page.Continuation), renewed, TestContext.Current.CancellationToken); SearchWorld.AssertWarm(f);
        long revision;
        await using (var db = world.Identity.TenantDb())
        {
            db.RepositoryActorGrants.Remove(await db.RepositoryActorGrants.SingleAsync(x => x.ActorId == provisioned.ActorId && x.RepositoryId == f.Serving.RepositoryId, TestContext.Current.CancellationToken));
            var access = await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            revision = ++access.Revision;
            ChangeFeed.Record(db, ChangeKind.TenantAccess, world.Identity.Tenant, (string?)null, revision);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await Eventual.UntilAsync(() => Task.FromResult(seen.Rows.Any(x => x.Kind == ChangeKind.TenantAccess && x.TenantId == world.Identity.Tenant && x.Revision >= revision)), "repository grant removal at Gateway");
        Assert.Equal(caller.ContinuityId, (await CallerAsync(api, issued.AccessToken!, proof: proof)).ContinuityId);
        // With its grant removed the key's selection matches no repository.
        var revoked = (await f.Serving.Forge.Search(true, InvocationChannel.Api).InvokeAsync(Search(), caller, TestContext.Current.CancellationToken)).Page;
        Assert.Empty(revoked.Results); Assert.Equal(0, revoked.Scope!.IncludedCount);

    }

}
