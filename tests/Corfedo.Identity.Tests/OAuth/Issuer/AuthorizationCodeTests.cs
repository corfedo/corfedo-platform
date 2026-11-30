using System.Net;
using System.Text.Json;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Identity.ClientConnections;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using OpenIddict.EntityFrameworkCore.Models;

namespace Corfedo.Identity.Tests.OAuth.Issuer;

[Trait("Category", "Integration")]
public sealed class AuthorizationCodeTests : IAsyncLifetime
{
    private OAuthWorld _world = null!;
    private IssuerServer _issuer = null!;
    private HttpClient _browser = null!;
    private HttpClient _client = null!;
    private Guid _session;

    public async ValueTask InitializeAsync()
    {
        _world = await OAuthWorld.CreateAsync();
        await _world.RegisterClientAsync();
        _issuer = await _world.StartIssuerAsync();
        _browser = _issuer.Client();
        _client = _issuer.Client();
        _session = await _issuer.SignInAsync(_browser);
    }

    public async ValueTask DisposeAsync() { _browser.Dispose(); _client.Dispose(); await _world.DisposeAsync(); }

    [Fact]
    public async Task Localhost_native_redirect_accepts_a_dynamic_port_through_the_issuer()
    {
        await _world.RegisterClientAsync("loopback", redirect: "http://localhost/corfedo/callback");
        const string redirect = "http://localhost:50123/corfedo/callback";
        var start = await OAuthClient.BeginAsync(_browser, clientId: OAuthWorld.ClientId("loopback"), redirect: redirect);
        Assert.True(start.Page.StatusCode == HttpStatusCode.OK, start.Html);
        using var response = await OAuthClient.SubmitAsync(_browser, start);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith(redirect + "?", response.Headers.Location!.AbsoluteUri);
        var code = OAuthClient.Code(response);
        Assert.NotNull(code);
        var tokens = await OAuthClient.ExchangeAsync(_client, code, start.Verifier, clientId: OAuthWorld.ClientId("loopback"), redirect: redirect);
        Assert.True(tokens.Succeeded, tokens.Error);
    }

    [Fact]
    public async Task Authorization_rejects_IP_literal_callbacks()
    {
        foreach (var host in new[] { "127.0.0.1", "[::1]" })
        {
            var start = await OAuthClient.BeginAsync(_browser, redirect: $"http://{host}:50123/callback");
            Assert.Equal(HttpStatusCode.BadRequest, start.Page.StatusCode);
            Assert.Null(start.Page.Headers.Location);
        }
    }

    [Fact]
    public async Task Authorization_flow_commits_a_tenant_bound_connection_before_the_code_is_delivered_and_exchanges_it_once()
    {
        var start = await OAuthClient.BeginAsync(_browser);
        Assert.True(start.Page.StatusCode == HttpStatusCode.OK, $"{(int)start.Page.StatusCode} {start.Page.Headers} {start.Html[..Math.Min(1500, start.Html.Length)]}");
        Assert.Contains("Native client", start.Html);
        var response = await OAuthClient.SubmitAsync(_browser, start);
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}");
        var code = OAuthClient.Code(response);
        Assert.NotNull(code);
        Assert.Equal(start.State, OAuthClient.Parameter(response, "state"));

        var signIn = await _world.Identity.ConnectionOfAsync(_world.Identity.Tenant);
        await using (var db = _world.Identity.SystemDb())
        {
            var connection = await db.ClientConnections.IgnoreQueryFilters().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal((_world.Identity.Tenant, _world.Identity.Actor, OAuthWorld.DefaultClientId), (connection.TenantId, connection.ActorId, connection.ClientId));
            Assert.Equal(ClientConnectionKind.Interactive, connection.Kind);
            Assert.Equal(["corfedo:repositories:code:read", "offline_access"], connection.CapabilityCeiling.Order());
            // The user's decision authorized the connection with the browser session as the credential.
            var authorized = Assert.Single(await db.AuditEvents.IgnoreQueryFilters().Where(x => x.Action == AuditActions.ConnectionAuthorized.Name
                && x.TenantId == _world.Identity.Tenant).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal((_world.Identity.Actor, AuditSourceKind.OAuth, AuditCredentialKind.Session, (Guid?)_session, AuditObjectKind.ClientConnection,
                    connection.ClientConnectionId.ToString("D")),
                (authorized.ActorId, authorized.Source, authorized.CredentialKind, authorized.CredentialReference, authorized.SubjectKind, authorized.SubjectKey));
            Assert.NotNull(authorized.NetworkAddress);
            // The entry reads as the app, references it and the sign-in connection the session used, and records the grant.
            Assert.Equal("Native client", authorized.SubjectLabel);
            var signInName = await db.SignInConnections.IgnoreQueryFilters().Where(x => x.ConnectionId == signIn).Select(x => x.Name)
                .SingleAsync(TestContext.Current.CancellationToken);
            var references = await db.AuditEventReferences.IgnoreQueryFilters()
                .Where(x => x.AuditEventId == authorized.AuditEventId && x.Role != AuditReferenceRole.Subject).OrderBy(x => x.Role)
                .Select(x => new { x.Role, x.Kind, x.Key, x.Label }).ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(new[]
            {
                new { Role = AuditReferenceRole.Connection, Kind = AuditObjectKind.SignInConnection, Key = signIn.ToString("D"), Label = (string?)signInName },
                new { Role = AuditReferenceRole.Client, Kind = AuditObjectKind.Client, Key = OAuthWorld.DefaultClientId, Label = (string?)"Native client" }
            }, references);
            var detail = JsonSerializer.Deserialize<ConnectionAuthorizedDetail>(authorized.Detail!, JsonSerializerOptions.Web)!;
            Assert.Equal((OAuthWorld.ApiUri.AbsoluteUri, ConnectionRepositories.All, (int?)null, false, "http://localhost"),
                (detail.Resource, detail.Repositories, detail.SelectedRepositories, detail.ExistingConsent, detail.Redirect));
            Assert.Equal(["corfedo:repositories:code:read", "offline_access"], detail.Scopes.Order());
            Assert.Equal(connection.AbsoluteExpiresAt!.Value, detail.ExpiresAt, TimeSpan.FromMilliseconds(1));
            Assert.Equal(connection.AuthenticationExpiresAt!.Value, detail.AuthenticationExpiresAt, TimeSpan.FromMilliseconds(1));
            Assert.Equal(connection.InactivityExpiresAt!.Value, detail.InactivityExpiresAt, TimeSpan.FromMilliseconds(1));
            Assert.Single(await db.ChangeFeed.IgnoreQueryFilters().Where(x => x.Kind == ChangeKind.ClientConnection && x.Key == connection.ClientConnectionId.ToString()).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        }

        var tokens = await OAuthClient.ExchangeAsync(_client, code!, start.Verifier);
        Assert.True(tokens.Succeeded, tokens.Error);
        Assert.NotNull(tokens.RefreshToken);
        var access = new JsonWebToken(tokens.AccessToken);
        Assert.Equal(OAuthWorld.IssuerUri.AbsoluteUri, access.Issuer);
        Assert.Equal([OAuthWorld.ApiUri.AbsoluteUri], access.Audiences);
        Assert.Equal(_world.Identity.Actor.ToString("D"), access.Subject);

        var replay = await OAuthClient.ExchangeAsync(_client, code!, start.Verifier);
        Assert.Equal("invalid_grant", replay.Error);
    }

    [Fact]
    public async Task Revocation_names_the_app_from_the_loaded_authorization_and_earlier_entries_keep_their_name()
    {
        var ct = TestContext.Current.CancellationToken;
        var issued = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        await using (var db = _world.Identity.SystemDb())
            await db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>().Where(x => x.ClientId == OAuthWorld.DefaultClientId)
                .ExecuteUpdateAsync(x => x.SetProperty(a => a.DisplayName, "Renamed client"), ct);

        var capture = new DatabaseCommandCapture();
        Assert.True(await _world.OperatorServicesAsync(services => services.GetRequiredService<ClientConnectionRevocation>().RevokeAsync(issued.Connection,
                _world.Operator("oauth-connection revoke"), ConnectionRevocationCause.Requested, null, ct), capture));
        // The framework's authorization lookup joins the application; the name needs no application query of its own.
        Assert.DoesNotContain(capture.Commands, sql => sql.Contains("FROM oauth.applications", StringComparison.Ordinal) && !sql.Contains("JOIN", StringComparison.Ordinal));

        await using var verify = _world.Identity.SystemDb();
        var entries = await verify.AuditEvents.IgnoreQueryFilters().Where(x => x.SubjectKey == issued.Connection.ToString("D"))
            .ToDictionaryAsync(x => x.Action, x => x, ct);
        Assert.Equal("Native client", entries[AuditActions.ConnectionAuthorized.Name].SubjectLabel);
        var revoked = entries[AuditActions.ConnectionRevoked.Name];
        Assert.Equal("Renamed client", revoked.SubjectLabel);
        var app = await verify.AuditEventReferences.IgnoreQueryFilters().SingleAsync(x => x.AuditEventId == revoked.AuditEventId && x.Role == AuditReferenceRole.Client, ct);
        Assert.Equal((OAuthWorld.DefaultClientId, "Renamed client"), (app.Key, app.Label));
    }
}
