using Corfedo.Data.Entities.OAuth;
using Corfedo.Identity.OAuth.Validation;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Entities.System;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using OpenIddict.EntityFrameworkCore.Models;

namespace Corfedo.Identity.Tests.OAuth.Issuer;

[Trait("Category", "Integration")]
public sealed class RefreshTokenTests : IAsyncLifetime
{
    private OAuthWorld _world = null!;
    private IssuerServer _issuer = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _world = await OAuthWorld.CreateAsync();
        await _world.RegisterClientAsync();
        _issuer = await _world.StartIssuerAsync();
        _client = _issuer.Client();
    }

    public async ValueTask DisposeAsync() { _client.Dispose(); await _world.DisposeAsync(); }

    [Fact]
    public async Task Refresh_keeps_connection_tenant_and_resource_and_rotates_credentials()
    {
        var issued = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        var refreshed = await OAuthClient.RefreshAsync(_client, issued.RefreshToken);
        Assert.True(refreshed.Succeeded, refreshed.Error);
        Assert.NotEqual(issued.RefreshToken, refreshed.RefreshToken);
        var access = new JsonWebToken(refreshed.AccessToken);
        Assert.Equal(issued.Authorization.ToString("D"), access.GetClaim("oi_au_id").Value);
        Assert.Equal([OAuthWorld.ApiUri.AbsoluteUri], access.Audiences);
        await using var db = _world.Identity.SystemDb();
        var connection = Assert.Single(await db.ClientConnections.IgnoreQueryFilters().ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(2, await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().CountAsync(x => x.Type == OpenIddict.Abstractions.OpenIddictConstants.TokenTypeIdentifiers.RefreshToken, cancellationToken: TestContext.Current.CancellationToken));
        // Each issuance renews the connection and announces its revision.
        Assert.True(connection.Revision > 1);
        Assert.Equal(Enumerable.Range(1, (int)connection.Revision).Select(x => (long)x), await db.ChangeFeed.IgnoreQueryFilters()
            .Where(x => x.Kind == ChangeKind.ClientConnection && x.Key == connection.ClientConnectionId.ToString()).OrderBy(x => x.Revision).Select(x => x.Revision)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Logging_out_of_the_browser_session_that_authorized_a_connection_does_not_end_it()
    {
        var issued = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        var session = issued.Session;
        // Logout revokes exactly this session row.
        await using (var db = _world.Identity.SystemDb())
        {
            (await db.AuthenticationSessions.SingleAsync(x => x.SessionId == session, cancellationToken: TestContext.Current.CancellationToken)).RevokedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var refreshed = await OAuthClient.RefreshAsync(_client, issued.RefreshToken);
        Assert.True(refreshed.Succeeded, refreshed.Error);
        await using var check = _world.Identity.SystemDb();
        var connection = await check.ClientConnections.IgnoreQueryFilters().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(_world.Identity.Connection, connection.UpstreamConnectionId);
        Assert.Equal(OpenIddict.Abstractions.OpenIddictConstants.Statuses.Valid,
            (await check.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().SingleAsync(x => x.Id == issued.Authorization, cancellationToken: TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task Refresh_can_narrow_but_never_widen_scopes_and_offline_access_stays_with_the_grant()
    {
        var issued = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        var widened = await OAuthClient.RefreshAsync(_client, issued.RefreshToken, scope: "corfedo:repositories:code:read corfedo:repositories:manage");
        Assert.Equal("invalid_scope", widened.Error);
        var narrowed = await OAuthClient.RefreshAsync(_client, issued.RefreshToken, scope: "corfedo:repositories:code:read");
        Assert.True(narrowed.Succeeded, narrowed.Error);
        Assert.Equal("corfedo:repositories:code:read", new JsonWebToken(narrowed.AccessToken).GetPayloadValue<string>("scope"));
    }

    [Fact]
    public async Task Refresh_fails_for_the_wrong_client_a_disallowed_client_a_suspended_membership_and_an_elapsed_authentication_age()
    {
        await _world.RegisterClientAsync("other-client");
        var issued = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, issued.RefreshToken, clientId: OAuthWorld.ClientId("other-client"))).Error);

        await _world.SetClientPolicyAsync(_world.Identity.Tenant, policy => policy.ApiAccess = ChannelAccessMode.Off);
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, issued.RefreshToken)).Error);
        await _world.SetClientPolicyAsync(_world.Identity.Tenant, policy => policy.ApiAccess = ChannelAccessMode.AllMembers);

        var expiring = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        await using (var db = _world.Identity.SystemDb())
        {
            // The stored evidence is immutable through the product model; age it directly to represent elapsed time.
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE oauth.client_connections SET \"AuthenticatedAt\" = {DateTimeOffset.UtcNow.AddHours(-25)} WHERE \"ClientConnectionId\" = {expiring.Connection}", cancellationToken: TestContext.Current.CancellationToken);
        }
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, expiring.RefreshToken)).Error);

        var suspended = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        await using (var db = _world.Identity.SystemDb())
        {
            var membership = await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == _world.Identity.Tenant && x.ActorId == _world.Identity.Actor, cancellationToken: TestContext.Current.CancellationToken);
            membership.State = Corfedo.Data.Entities.Identity.MembershipState.Suspended;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, suspended.RefreshToken)).Error);
    }

    [Fact]
    public async Task Two_simultaneous_refreshes_yield_one_rotation_and_replay_revokes_the_family_only()
    {
        var family = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        var independent = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        var second = await _world.StartIssuerAsync();
        using var other = second.Client();
        var results = await Task.WhenAll(OAuthClient.RefreshAsync(_client, family.RefreshToken), OAuthClient.RefreshAsync(other, family.RefreshToken));
        Assert.Single(results, x => x.Succeeded);
        Assert.Single(results, x => x.Error == "invalid_grant");
        var winner = results.Single(x => x.Succeeded);
        // Replay of the consumed token revokes the winning family, durably, and announces it to the change feed.
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, family.RefreshToken)).Error);
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(other, winner.RefreshToken!)).Error);
        Assert.True((await OAuthClient.RefreshAsync(_client, independent.RefreshToken)).Succeeded);
        await using var db = _world.Identity.SystemDb();
        var refreshTokens = await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().Where(x => x.Authorization!.Id == family.Authorization && x.Type == OpenIddict.Abstractions.OpenIddictConstants.TokenTypeIdentifiers.RefreshToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, refreshTokens.Count);
        Assert.All(refreshTokens, token => Assert.NotEqual("valid", token.Status));
        Assert.True(await db.ChangeFeed.IgnoreQueryFilters().AnyAsync(x => x.Kind == ChangeKind.ClientConnection && x.Key == family.Connection.ToString() && x.Revision > 1, cancellationToken: TestContext.Current.CancellationToken));
        Assert.True(await db.AuditEvents.IgnoreQueryFilters().AnyAsync(x => x.Action == "oauth.connection.replay_revoked" && x.SubjectKey == family.Connection.ToString(), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("valid", (await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().SingleAsync(x => x.Id == independent.Authorization, cancellationToken: TestContext.Current.CancellationToken)).Status);
    }
    [Fact]
    public async Task Tightening_inactivity_policy_applies_to_existing_connections_from_their_last_committed_redemption()
    {
        var issued = await Flows.AuthorizeAsync(_world, _issuer, _world.Identity.Tenant);
        await using var db = _world.Identity.SystemDb();
        var lastRedemption = DateTimeOffset.UtcNow.AddHours(-2);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE oauth.client_connections SET \"LastUsedAt\" = {lastRedemption} WHERE \"ClientConnectionId\" = {issued.Connection}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True((await ClientConnectionAuthority.ReadAsync(db, issued.Authorization, _world.Settings().OAuth.Human, _world.Settings().ApiKeys, DateTimeOffset.UtcNow, TestContext.Current.CancellationToken))!.IsCurrent);
        db.ClientPolicies.Add(new() { TenantId = issued.Tenant, InactivityExpirySeconds = 3600 });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var current = await ClientConnectionAuthority.ReadAsync(db, issued.Authorization, _world.Settings().OAuth.Human, _world.Settings().ApiKeys, DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        Assert.Equal(ClientConnectionDenial.Inactive, current!.Denial);
        Assert.Equal(lastRedemption.AddHours(1).ToUnixTimeSeconds(), current.ExpiresAt.ToUnixTimeSeconds());
        Assert.Equal("invalid_grant", (await OAuthClient.RefreshAsync(_client, issued.RefreshToken)).Error);
    }

}
