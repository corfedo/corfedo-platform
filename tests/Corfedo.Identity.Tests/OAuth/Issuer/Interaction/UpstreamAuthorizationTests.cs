using System.Net;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.Tests.OAuth.Issuer.Interaction;

/// <summary>Native client → issuer on the workspace host → upstream OIDC provider → callback → workspace policy → code exchange.</summary>
[Trait("Category", "Integration")]
public sealed class UpstreamAuthorizationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Invalid fresh evidence is an authentication older than the workspace's maximum age or one whose time the provider does not state.
    [Theory]
    [InlineData("required-provider", true)]
    [InlineData("fresh", true)]
    [InlineData("fresh", false)]
    [InlineData("fresh", false, true)]
    [InlineData("assurance", true)]
    [InlineData("assurance", false)]
    public async Task The_host_workspace_reauthenticates_with_its_policy_and_preserves_the_authorization_transaction(string requirement, bool validEvidence,
        bool unstatedAuthTime = false)
    {
        await using var world = await OAuthWorld.CreateAsync();
        var secondProvider = await world.StartProviderAsync();
        var b = world.Identity.OtherTenant;
        Guid secondConnection;
        await using (var db = world.Identity.SystemDb())
        {
            // The pages name the workspace the transaction is for.
            (await db.Tenants.IgnoreQueryFilters().SingleAsync(x => x.TenantId == b, Ct)).Name = "Intended B";
            // The workspace's second connection stays outside its allowed set until the test requires it.
            secondConnection = world.Identity.AddConnection(db, b, secondProvider.Issuer, secondProvider.ClientId, allowed: false, name: "Required provider");
            if (requirement == "fresh") db.ClientPolicies.Add(new() { TenantId = b, MaxAuthenticationAgeSeconds = 300 });
            if (requirement == "assurance") db.ClientPolicies.Add(new() { TenantId = b, RequiredAuthenticationContextClass = "urn:test:mfa", RequiredAuthenticationMethod = "otp" });
            await db.SaveChangesAsync(Ct);
        }
        await world.RegisterClientAsync();
        var first = await world.StartIssuerAsync();
        var second = await world.StartIssuerAsync();
        var origin = OAuthWorld.OtherIssuerUri;
        // Upstream callbacks return to the workspace host on another replica than the one that started the sign-in.
        var cookies = new CookieContainer();
        using var browser = first.Client(cookies: cookies, host: origin.Host);
        using var replica = second.Client(cookies: cookies, host: origin.Host);
        await using var sessions = world.Identity.SystemDb();
        var sessionsBefore = await sessions.AuthenticationSessions.CountAsync(Ct);

        // An anonymous OAuth transaction signs in through the only connection the workspace admits.
        var start = await OAuthClient.BeginAsync(browser, resource: WorkspaceResources.Api(origin).AbsoluteUri);
        await second.CompleteSignInAsync(replica, start.Page, authenticatedAt: DateTimeOffset.UtcNow.AddHours(-1));
        if (requirement == "required-provider") await RequireConnectionAsync(world, first, b, secondConnection);
        var offered = await browser.GetAsync(start.Url, Ct);
        var form = start with { Page = offered, Html = await offered.Content.ReadAsStringAsync(Ct) };
        Assert.Contains("Intended B", form.Html);
        Assert.Contains("Sign-in required", form.Html);
        using var denied = await OAuthClient.SubmitAsync(browser, form);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        var targetProvider = requirement == "required-provider" ? secondProvider : world.Provider;
        targetProvider.Amr = validEvidence || requirement != "assurance" ? ["pwd", "otp"] : ["pwd"];
        using var transition = await OAuthClient.SubmitAsync(browser, form, decision: "authenticate");
        Assert.Equal(HttpStatusCode.Redirect, transition.StatusCode);
        Assert.StartsWith(targetProvider.Issuer + "/authorize", transition.Headers.Location!.ToString());
        // Evidence older than the workspace's maximum age does not satisfy a fresh authentication.
        var authenticatedAt = validEvidence || requirement != "fresh" ? DateTimeOffset.UtcNow : DateTimeOffset.UtcNow.AddHours(-1);
        using var resumedResponse = await second.CallbackAsync(replica, transition, authenticatedAt: authenticatedAt, acr: "urn:test:mfa",
            statesAuthTime: !unstatedAuthTime);
        if (!validEvidence)
        {
            Assert.Equal(SignInFailure.Failed, OidcTestWorkspace.FailureReason(resumedResponse));
            await using var rejectedState = world.Identity.SystemDb();
            Assert.Empty(await rejectedState.ClientConnections.IgnoreQueryFilters().ToListAsync(Ct));
            Assert.Equal(sessionsBefore + 1, await rejectedState.AuthenticationSessions.CountAsync(Ct));
            return;
        }
        Assert.Equal(HttpStatusCode.Redirect, resumedResponse.StatusCode);
        Assert.Equal(requirement == "fresh" ? "300" : "86400", targetProvider.LastMaxAge);
        using var resumed = await browser.GetAsync(resumedResponse.Headers.Location!.OriginalString, Ct);
        var ready = start with { Page = resumed, Html = await resumed.Content.ReadAsStringAsync(Ct) };
        Assert.Contains("Intended B", ready.Html);
        Assert.DoesNotContain("Sign-in required", ready.Html);
        using var authorized = await OAuthClient.SubmitAsync(browser, ready);
        Assert.Equal(start.State, OAuthClient.Parameter(authorized, "state"));
        var code = OAuthClient.Code(authorized);
        Assert.NotNull(code);
        var tokens = await OAuthClient.ExchangeAsync(browser, code, start.Verifier);
        Assert.True(tokens.Succeeded, tokens.Error);
        await using var check = world.Identity.SystemDb();
        var connection = await check.ClientConnections.IgnoreQueryFilters().SingleAsync(Ct);
        Assert.Equal(b, connection.TenantId);
        Assert.Equal(requirement == "required-provider" ? secondConnection : await world.Identity.ConnectionOfAsync(b), connection.UpstreamConnectionId);
        Assert.Equal("urn:test:mfa", connection.AuthenticationContextClass);
        Assert.Contains("otp", connection.AuthenticationMethods);
        Assert.Equal(1, targetProvider.RedeemedCodes - (requirement == "required-provider" ? 0 : 1));
    }

    // The workspace now allows only another connection; the existing session must reauthenticate through it.
    private static async Task RequireConnectionAsync(OAuthWorld world, IssuerServer issuer, Guid tenant, Guid connection)
    {
        await using (var db = world.Identity.SystemDb())
        {
            db.TenantSignInConnections.RemoveRange(await db.TenantSignInConnections.IgnoreQueryFilters().Where(x => x.TenantId == tenant).ToListAsync());
            await db.SaveChangesAsync();
            db.TenantSignInConnections.Add(new() { TenantId = tenant, ConnectionId = connection, Preferred = true });
            Corfedo.Runtime.Changes.ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.TenantAccess, tenant, null, 2);
            await db.SaveChangesAsync();
        }
        var policies = issuer.Services.GetRequiredService<Corfedo.Runtime.Snapshots.SnapshotStore<Guid, Corfedo.Identity.SignIn.TenantSignInPolicy>>();
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () => (await policies.GetAsync(tenant, CancellationToken.None))?.Connections.Any(x => x.ConnectionId == connection) == true,
            "the sign-in policy to require the new connection");
    }
}
