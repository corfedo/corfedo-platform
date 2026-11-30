using Corfedo.Data.Entities.System;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;

namespace Corfedo.Identity.Tests.ApiKeys;

[Trait("Category", "Integration")]
public sealed class ApiKeyLifecycleTests : IAsyncLifetime
{
    private OAuthWorld _world = null!;
    private IssuerServer _first = null!, _second = null!;
    private HttpClient _a = null!, _b = null!;
    private readonly ApiKeySigningKey _original = new(), _next = new();
    private readonly DpopKey _proof = new();
    private string _clientId = "";
    private Guid _actor;
    private Guid _connection;

    public async ValueTask InitializeAsync()
    {
        _world = await OAuthWorld.CreateAsync();
        var created = await ApiKeyWorld.CreateAsync(_world, "Lifecycle", _world.Identity.Tenant, _original);
        _connection = created.ClientConnectionId; _clientId = created.ClientId; _actor = created.ActorId;
        _first = await _world.StartIssuerAsync();
        _second = await _world.StartIssuerAsync();
        _a = _first.Client(); _b = _second.Client();
    }

    public async ValueTask DisposeAsync() { _a.Dispose(); _b.Dispose(); _original.Dispose(); _next.Dispose(); _proof.Dispose(); await _world.DisposeAsync(); }

    private Task<TokenResult> IssueAsync(HttpClient client, ApiKeySigningKey key, string? scope = null, string? resource = null) =>
        OAuthClient.AssertionAsync(client, _clientId, key.Assertion(_clientId), scope, resource, _proof);

    [Fact]
    public async Task Api_key_issuance_reuses_one_stable_grant_across_replicas_without_a_refresh_token()
    {
        var first = await IssueAsync(_a, _original);
        var second = await IssueAsync(_b, _original, "corfedo:repositories:code:read", OAuthWorld.ApiUri.AbsoluteUri);
        Assert.True(first.Succeeded, first.Error); Assert.True(second.Succeeded, second.Error);
        Assert.Null(first.RefreshToken);
        var one = new JsonWebToken(first.AccessToken); var two = new JsonWebToken(second.AccessToken);
        Assert.Equal(one.GetClaim("oi_au_id").Value, two.GetClaim("oi_au_id").Value);
        Assert.Equal([OAuthWorld.ApiUri.AbsoluteUri], one.Audiences);
        var api = await _world.StartApiAsync();
        using var reader = _proof.Client(api, first.AccessToken!);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/connection", TestContext.Current.CancellationToken)).StatusCode);
        await using var db = _world.Identity.SystemDb();
        Assert.Single(await db.ClientConnections.IgnoreQueryFilters().Where(x => x.ClientConnectionId == _connection).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().CountAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Api_key_issuance_denies_unprovisioned_scope_resource_and_offline_access()
    {
        var manage = await IssueAsync(_a, _original, "corfedo:repositories:manage");
        var offline = await IssueAsync(_a, _original, "corfedo:repositories:code:read offline_access");
        var mcp = await IssueAsync(_a, _original, resource: OAuthWorld.McpUri.AbsoluteUri);
        // The framework rejects unregistered scopes, offline_access for client credentials and unpermitted resources before product code runs.
        Assert.Equal("invalid_scope", manage.Error);
        Assert.Equal("invalid_request", offline.Error);
        Assert.Equal("invalid_target", mcp.Error);
    }

    [Fact]
    public async Task Key_rotation_adds_an_overlap_key_and_retiring_the_old_key_blocks_only_new_assertions()
    {
        var before = await IssueAsync(_a, _original);
        await ApiKeyWorld.ReplaceAsync(_world, _connection, [_original.Private.KeyId!], _next);
        Assert.True((await IssueAsync(_b, _next)).Succeeded);
        Assert.True((await IssueAsync(_a, _original)).Succeeded);
        await ApiKeyWorld.ReplaceAsync(_world, _connection, [_next.Private.KeyId!]);
        Assert.Equal("invalid_client", (await IssueAsync(_a, _original)).Error);
        Assert.True((await IssueAsync(_b, _next)).Succeeded);
        // Retiring a signing key preserves access tokens until expiry or connection revocation.
        await using var db = _world.Identity.SystemDb();
        var token = await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().FirstAsync(x => x.ReferenceId == null && x.Status == "valid" && x.Authorization!.Status == "valid", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("valid", token.Status);
        Assert.NotNull(before.AccessToken);
        var api = await _world.StartApiAsync();
        using var reader = _proof.Client(api, before.AccessToken!);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/connection", TestContext.Current.CancellationToken)).StatusCode);
        await ApiKeyWorld.RevokeAsync(_world, _connection);
        await api.WaitForFeedAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await reader.GetAsync("/api/v1/connection", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Revoking_one_key_denies_its_issuance_and_tokens_and_does_not_reactivate_it_or_affect_a_sibling()
    {
        var first = await IssueAsync(_a, _original);
        Assert.True(first.Succeeded);
        var sibling = await ApiKeyWorld.CreateAsync(_world, "Sibling", _world.Identity.Tenant, _next, actor: _actor);
        Assert.True(await ApiKeyWorld.RevokeAsync(_world, _connection));
        Assert.False(await ApiKeyWorld.RevokeAsync(_world, _connection));
        Assert.NotNull((await IssueAsync(_b, _original)).Error);
        Assert.Equal(Contracts.Execution.FailureCode.Conflict, (await Assert.ThrowsAsync<Contracts.Execution.OperationFailure>(() =>
            ApiKeyWorld.ReplaceAsync(_world, _connection, [_original.Private.KeyId!], _next))).Code);
        Assert.NotNull((await IssueAsync(_a, _original)).Error);
        var api = await _world.StartApiAsync();
        using var revoked = _proof.Client(api, first.AccessToken!);
        Assert.Equal(HttpStatusCode.Unauthorized, (await revoked.GetAsync("/api/v1/connection", TestContext.Current.CancellationToken)).StatusCode);
        var other = await OAuthClient.AssertionAsync(_b, sibling.ClientId, _next.Assertion(sibling.ClientId), proofKey: _proof);
        Assert.True(other.Succeeded, other.Error);
        using var current = _proof.Client(api, other.AccessToken!);
        Assert.Equal(HttpStatusCode.OK, (await current.GetAsync("/api/v1/connection", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal([_original.Private.KeyId], await _world.OperatorServicesAsync(async services =>
        {
            var applications = services.GetRequiredService<IOpenIddictApplicationManager>();
            var keys = await applications.GetJsonWebKeySetAsync((await applications.FindByClientIdAsync(_clientId, default))!, default);
            return keys!.Keys.Select(x => x.Kid).ToArray();
        }));
        Assert.False((await _world.OperatorAsync((registry, _) => registry.ConnectionStatusAsync(_connection, default)))!.Valid);
        await using var db = _world.Identity.SystemDb();
        Assert.Equal("revoked", (await db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().SingleAsync(x => x.Application!.ClientId == _clientId, cancellationToken: TestContext.Current.CancellationToken)).Status);
        Assert.True(await db.ChangeFeed.IgnoreQueryFilters().AnyAsync(x => x.Kind == ChangeKind.ClientConnection && x.Key == _connection.ToString() && x.Revision > 1, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Provisioning_rejects_private_material_weak_keys_and_a_missing_membership()
    {
        using var ec = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var withPrivate = System.Text.Json.JsonSerializer.Serialize(Microsoft.IdentityModel.Tokens.JsonWebKeyConverter.ConvertFromECDsaSecurityKey(
            new Microsoft.IdentityModel.Tokens.ECDsaSecurityKey(ec)));
        var failure = Assert.Throws<Contracts.Execution.OperationFailure>(() => Corfedo.Identity.ApiKeys.ApiKeyKeys.ParsePublicKey(withPrivate));
        Assert.Contains("public", failure.Message);
        using var small = System.Security.Cryptography.RSA.Create(1024);
        var weak = System.Text.Json.JsonSerializer.Serialize(Microsoft.IdentityModel.Tokens.JsonWebKeyConverter.ConvertFromRSASecurityKey(
            new Microsoft.IdentityModel.Tokens.RsaSecurityKey(small.ExportParameters(false))));
        Assert.Throws<Contracts.Execution.OperationFailure>(() => Corfedo.Identity.ApiKeys.ApiKeyKeys.ParsePublicKey(weak));
        await Assert.ThrowsAsync<Contracts.Execution.OperationFailure>(() => ApiKeyWorld.CreateAsync(_world, "Orphan", _world.Identity.Tenant,
            _original, actor: Guid.NewGuid()));
    }
}
