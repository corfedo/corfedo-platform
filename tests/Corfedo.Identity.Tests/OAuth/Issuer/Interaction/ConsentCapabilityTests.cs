using System.Net;
using Corfedo.Contracts.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Corfedo.Identity.Tests.OAuth.Issuer.Interaction;

[Trait("Category", "Integration")]
public sealed class ConsentCapabilityTests
{
    private const string Requested = "corfedo:repositories:code:read corfedo:repositories:dependencies:read corfedo:repositories:security:read corfedo:ai:invoke offline_access";

    [Fact]
    public async Task Consent_offers_every_requested_capability_checked_and_grants_only_the_checked_ones()
    {
        await using var world = await OAuthWorld.CreateAsync();
        await world.RegisterClientAsync();
        var issuer = await world.StartIssuerAsync(); using var browser = issuer.Client();
        await issuer.SignInAsync(browser);
        var start = await OAuthClient.BeginAsync(browser, scope: Requested);
        Assert.True(start.Page.StatusCode == HttpStatusCode.OK, start.Html);
        Assert.Equal([ClientScopes.RepositoriesCodeRead, ClientScopes.RepositoriesDependenciesRead, ClientScopes.RepositoriesSecurityRead, ClientScopes.AiInvoke],
            OAuthClient.CheckedCapabilities(start.Html));
        Assert.DoesNotContain("value=\"offline_access\"", start.Html);

        var complete = await OAuthClient.SubmitAsync(browser, start, capabilities: [ClientScopes.RepositoriesCodeRead, ClientScopes.RepositoriesDependenciesRead]);
        var code = OAuthClient.Code(complete); Assert.NotNull(code);
        using var client = issuer.Client();
        var tokens = await OAuthClient.ExchangeAsync(client, code, start.Verifier);
        Assert.True(tokens.Succeeded, tokens.Error);
        string[] granted = [ClientScopes.RepositoriesCodeRead, ClientScopes.RepositoriesDependenciesRead, "offline_access"];
        Assert.Equal(granted.Order(), Scopes(tokens.AccessToken!));
        var refreshed = await OAuthClient.RefreshAsync(client, tokens.RefreshToken!);
        Assert.True(refreshed.Succeeded, refreshed.Error);
        Assert.Equal(granted.Order(), Scopes(refreshed.AccessToken!));
        await using var db = world.Identity.SystemDb();
        Assert.Equal(granted.Order(), (await db.ClientConnections.IgnoreQueryFilters().SingleAsync(TestContext.Current.CancellationToken)).CapabilityCeiling.Order());
        Assert.Equal(granted.Order(), (await db.ClientConsents.IgnoreQueryFilters().SingleAsync(TestContext.Current.CancellationToken)).Capabilities.Order());
    }

    [Fact]
    public async Task Consent_shows_an_unusable_choice_again_without_consuming_the_interaction()
    {
        await using var world = await OAuthWorld.CreateAsync();
        await world.RegisterClientAsync();
        var issuer = await world.StartIssuerAsync(); using var browser = issuer.Client();
        await issuer.SignInAsync(browser);
        var start = await OAuthClient.BeginAsync(browser, scope: Requested);
        foreach (var (capabilities, message) in new (string[], string)[]
        {
            ([], "Choose at least one permission."),
            ([ClientScopes.RepositoriesCodeRead, ClientScopes.ContextsRead], "The permission choice is invalid."),
            ([ClientScopes.RepositoriesCodeRead, ClientScopes.RepositoriesCodeRead], "The permission choice is invalid.")
        })
        {
            using var response = await OAuthClient.SubmitAsync(browser, start, capabilities: capabilities);
            var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains(message, html);
            Assert.Equal(capabilities.Distinct().Where(x => Requested.Split(" ").Contains(x)).Order(), OAuthClient.CheckedCapabilities(html).Order());
            Assert.Contains("value=\"allow\"", html);
        }
        await using (var db = world.Identity.SystemDb())
        {
            Assert.Empty(await db.ClientConnections.IgnoreQueryFilters().ToArrayAsync(TestContext.Current.CancellationToken));
            Assert.Empty(await db.AuthorizationInteractionUses.ToArrayAsync(TestContext.Current.CancellationToken));
        }
        var complete = await OAuthClient.SubmitAsync(browser, start, capabilities: [ClientScopes.RepositoriesSecurityRead]);
        Assert.NotNull(OAuthClient.Code(complete));
    }

    private static IEnumerable<string> Scopes(string accessToken) =>
        new JsonWebToken(accessToken).GetPayloadValue<string>("scope").Split(' ').Order();
}
