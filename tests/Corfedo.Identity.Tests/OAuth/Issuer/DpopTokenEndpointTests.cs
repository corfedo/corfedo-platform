using System.Net;
using System.Text.Json;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Entities.Identity;
using Corfedo.Identity.OAuth.Issuer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.Tests.OAuth.Issuer;

[Trait("Category", "Integration")]
public sealed class DpopTokenEndpointTests : IAsyncLifetime
{
    private OAuthWorld _world = null!;
    private IssuerServer _issuer = null!;
    private readonly DpopKey _key = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _world = await OAuthWorld.CreateAsync();
        await _world.RegisterClientAsync();
        _issuer = await _world.StartIssuerAsync();
    }

    public async ValueTask DisposeAsync() { _key.Dispose(); await _world.DisposeAsync(); }

    private async Task<Dictionary<string, string>> CodeAsync(string clientId = OAuthWorld.DefaultClientId)
    {
        using var browser = _issuer.Client();
        await _issuer.SignInAsync(browser);
        var start = await OAuthClient.BeginAsync(browser, clientId);
        var code = OAuthClient.Code(await OAuthClient.SubmitAsync(browser, start));
        Assert.NotNull(code);
        return new() { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = start.Verifier,
            ["client_id"] = clientId, ["redirect_uri"] = OAuthClient.Redirect };
    }

    private static async Task<TokenResult> PostAsync(IssuerServer issuer, Dictionary<string, string> form, params string[] proofs)
    {
        using var client = issuer.Client();
        return await OAuthClient.TokenAsync(client, form, Ct, proofs);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("malformed")]
    [InlineData("duplicate")]
    [InlineData("method")]
    [InlineData("uri")]
    [InlineData("ath")]
    [InlineData("stale")]
    public async Task Invalid_proofs_are_denied_before_code_redemption_and_never_recorded(string fault)
    {
        var form = await CodeAsync();
        var proof = fault switch
        {
            "empty" => "", "malformed" => "a.b.c", "method" => _key.Proof(method: "GET"),
            "uri" => _key.Proof(endpoint: new("https://forged.test/oauth/token")),
            "ath" => _key.Proof(accessToken: "token"),
            "stale" => _key.Proof(issuedAt: DateTimeOffset.UtcNow.AddMinutes(-2)), _ => _key.Proof()
        };
        var denied = await PostAsync(_issuer, form, fault == "duplicate" ? [proof, proof] : [proof]);
        Assert.Equal(HttpStatusCode.BadRequest, denied.Status);
        Assert.Equal("invalid_dpop_proof", denied.Error);
        await using var db = _world.Identity.SystemDb();
        Assert.Empty(await db.DpopProofUses.IgnoreQueryFilters().ToArrayAsync(Ct));
        Assert.True((await PostAsync(_issuer, form)).Succeeded);
    }

    [Fact]
    public async Task A_proof_is_consumed_once_across_replicas_and_restart_and_jti_is_scoped_to_the_key()
    {
        var other = await _world.StartIssuerAsync();
        var proof = _key.Proof(jti: "shared");
        var forms = new[] { await CodeAsync(), await CodeAsync() };
        var results = await Task.WhenAll(PostAsync(_issuer, forms[0], proof), PostAsync(other, forms[1], proof));
        Assert.Single(results, x => x.Succeeded);
        Assert.Single(results, x => x.Error == "invalid_dpop_proof" && x.Status == HttpStatusCode.BadRequest);
        await other.DisposeAsync();
        var restarted = await _world.StartIssuerAsync();
        Assert.Equal("invalid_dpop_proof", (await PostAsync(restarted, await CodeAsync(), proof)).Error);
        using var different = new DpopKey();
        Assert.True((await PostAsync(restarted, await CodeAsync(), different.Proof(jti: "shared"))).Succeeded);
        await using var db = _world.Identity.SystemDb();
        var rows = await db.DpopProofUses.IgnoreQueryFilters().Where(x => x.Jti == "shared").ToArrayAsync(Ct);
        Assert.Equal(2, rows.Length);
        Assert.Contains(rows, x => x.Jkt == _key.Thumbprint);
        Assert.Contains(rows, x => x.Jkt == different.Thumbprint);
    }

    [Fact]
    public async Task Failed_commit_rolls_back_proof_consumption_and_code_redemption()
    {
        var failing = await _world.StartIssuerAsync(observer: new CommitFailure());
        var form = await CodeAsync();
        var proof = _key.Proof();
        using var client = failing.Client();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/token") { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("DPoP", proof);
        using var response = await client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        await using var db = _world.Identity.SystemDb();
        Assert.Empty(await db.DpopProofUses.IgnoreQueryFilters().ToArrayAsync(Ct));
        Assert.True((await PostAsync(_issuer, form, proof)).Succeeded);
    }

    [Fact]
    public async Task A_decided_issuance_denial_commits_proof_consumption_without_redeeming_the_code()
    {
        var form = await CodeAsync();
        var proof = _key.Proof(jti: "denied");
        await using (var db = _world.Identity.SystemDb())
        {
            (await db.Actors.SingleAsync(x => x.ActorId == _world.Identity.Actor, Ct)).State = ActorState.Disabled;
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal("invalid_grant", (await PostAsync(_issuer, form, proof)).Error);
        await using (var db = _world.Identity.SystemDb())
        {
            Assert.True(await db.DpopProofUses.IgnoreQueryFilters().AnyAsync(x => x.Jkt == _key.Thumbprint && x.Jti == "denied", Ct));
            (await db.Actors.SingleAsync(x => x.ActorId == _world.Identity.Actor, Ct)).State = ActorState.Active;
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal("invalid_dpop_proof", (await PostAsync(_issuer, form, proof)).Error);
        Assert.True((await PostAsync(_issuer, form, _key.Proof())).Succeeded);
    }

    [Fact]
    public async Task Database_clock_rejects_expired_proofs_even_when_the_issuer_clock_accepts_them()
    {
        var delayed = await _world.StartIssuerAsync(time: new OffsetTime(TimeSpan.FromMinutes(-2)));
        var proof = _key.Proof(issuedAt: DateTimeOffset.UtcNow.AddMinutes(-2));
        Assert.Equal("invalid_dpop_proof", (await PostAsync(delayed, await CodeAsync(), proof)).Error);
        await using var db = _world.Identity.SystemDb();
        Assert.Empty(await db.DpopProofUses.IgnoreQueryFilters().ToArrayAsync(Ct));
    }

    [Fact]
    public async Task Discovery_advertises_only_ES256_for_DPoP()
    {
        using var client = _issuer.Client();
        using var response = await client.GetAsync("/.well-known/openid-configuration", Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        using var json = JsonDocument.Parse(body);
        Assert.Equal(["ES256"], json.RootElement.GetProperty("dpop_signing_alg_values_supported").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task Pruning_is_bounded_keeps_live_proofs_and_does_not_reopen_expired_proofs()
    {
        var form = await CodeAsync();
        var proof = _key.Proof(jti: "live");
        Assert.True((await PostAsync(_issuer, form, proof)).Succeeded);
        await using (var db = _world.Identity.SystemDb())
        {
            db.DpopProofUses.AddRange(Enumerable.Range(0, 3).Select(x => new DpopProofUse
                { Jkt = _key.Thumbprint, Jti = "old" + x, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }));
            await db.SaveChangesAsync(Ct);
        }
        var options = _world.Settings(o => o.Maintenance = o.Maintenance with { BatchSize = 2, MaximumBatchesPerRun = 1 });
        var result = await _world.IssuerServicesAsync(services => services.GetRequiredService<OAuthMaintenance>().RunAsync(Ct), ProfileHost.Values(options.Maintenance));
        Assert.Equal(2, result.DpopProofsRemoved);
        await using (var db = _world.Identity.SystemDb())
            Assert.Equal(2, await db.DpopProofUses.IgnoreQueryFilters().CountAsync(Ct));
        Assert.Equal("invalid_dpop_proof", (await PostAsync(_issuer, await CodeAsync(), proof)).Error);
        var delayed = await _world.StartIssuerAsync(time: new OffsetTime(TimeSpan.FromMinutes(-2)));
        Assert.Equal("invalid_dpop_proof", (await PostAsync(delayed, await CodeAsync(),
            _key.Proof(jti: "old0", issuedAt: DateTimeOffset.UtcNow.AddMinutes(-2)))).Error);
    }

    [Fact]
    public async Task Api_keys_require_a_proof_and_issue_short_bound_tokens_with_authoritative_last_use()
    {
        using var signing = new ApiKeySigningKey();
        var created = await ApiKeyWorld.CreateAsync(_world, "Bound", _world.Identity.Tenant, signing);
        using var client = _issuer.Client();
        var missing = await OAuthClient.AssertionAsync(client, created.ClientId, signing.Assertion(created.ClientId));
        Assert.Equal(HttpStatusCode.BadRequest, missing.Status);
        Assert.Equal("invalid_dpop_proof", missing.Error);
        var before = DateTimeOffset.UtcNow;
        var issued = await OAuthClient.AssertionAsync(client, created.ClientId, signing.Assertion(created.ClientId), proofKey: _key);
        Assert.True(issued.Succeeded, issued.Error);
        Assert.Equal("DPoP", issued.TokenType);
        Assert.Null(issued.RefreshToken);
        var token = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(issued.AccessToken);
        using var cnf = JsonDocument.Parse(token.GetClaim("cnf").Value);
        Assert.Equal(_key.Thumbprint, cnf.RootElement.GetProperty("jkt").GetString());
        var issuedAt = DateTime.UnixEpoch.AddSeconds(long.Parse(token.GetClaim("iat").Value, System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(token.ValidTo - issuedAt <= _world.Settings().OAuth.AccessTokenLifetime);
        await using var db = _world.Identity.SystemDb();
        var connection = await db.ClientConnections.IgnoreQueryFilters().SingleAsync(x => x.ClientConnectionId == created.ClientConnectionId, Ct);
        Assert.Null(connection.DpopJkt);
        Assert.True(connection.LastUsedAt >= before);
        Assert.Equal(2, connection.Revision);
        Assert.True(await db.ChangeFeed.IgnoreQueryFilters().AnyAsync(x => x.Key == created.ClientConnectionId.ToString() && x.Revision == 2, Ct));
    }

    [Fact]
    public async Task Required_native_code_exchange_binds_the_connection_and_refresh_cannot_change_or_omit_the_key()
    {
        var required = await _world.RegisterClientAsync("required", requireDpop: true);
        var form = await CodeAsync(required);
        Assert.Equal("invalid_dpop_proof", (await PostAsync(_issuer, form)).Error);
        var issued = await PostAsync(_issuer, form, _key.Proof());
        Assert.True(issued.Succeeded, issued.Error);
        Assert.Equal("DPoP", issued.TokenType);
        await using (var db = _world.Identity.SystemDb())
            Assert.Equal(_key.Thumbprint, (await db.ClientConnections.IgnoreQueryFilters().SingleAsync(x => x.ClientId == required, Ct)).DpopJkt);
        using var client = _issuer.Client();
        using var other = new DpopKey();
        Assert.Equal("invalid_dpop_proof", (await OAuthClient.RefreshAsync(client, issued.RefreshToken!, required, proofKey: other)).Error);
        Assert.Equal("invalid_dpop_proof", (await OAuthClient.RefreshAsync(client, issued.RefreshToken!, required)).Error);
        var refreshed = await OAuthClient.RefreshAsync(client, issued.RefreshToken!, required, proofKey: _key);
        Assert.True(refreshed.Succeeded, refreshed.Error);
        Assert.Equal("DPoP", refreshed.TokenType);
        using var cnf = JsonDocument.Parse(new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(refreshed.AccessToken).GetClaim("cnf").Value);
        Assert.Equal(_key.Thumbprint, cnf.RootElement.GetProperty("jkt").GetString());
    }

    [Fact]
    public async Task Optional_native_without_proof_stays_bearer_and_refresh_cannot_add_a_binding()
    {
        var issued = await PostAsync(_issuer, await CodeAsync());
        Assert.True(issued.Succeeded, issued.Error);
        Assert.Equal("Bearer", issued.TokenType);
        Assert.False(new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(issued.AccessToken).TryGetClaim("cnf", out _));
        using var client = _issuer.Client();
        Assert.Equal("invalid_dpop_proof", (await OAuthClient.RefreshAsync(client, issued.RefreshToken!, proofKey: _key)).Error);
        var refreshed = await OAuthClient.RefreshAsync(client, issued.RefreshToken!);
        Assert.True(refreshed.Succeeded, refreshed.Error);
        Assert.Equal("Bearer", refreshed.TokenType);
        await using var db = _world.Identity.SystemDb();
        Assert.Null((await db.ClientConnections.IgnoreQueryFilters().SingleAsync(Ct)).DpopJkt);
    }

    private sealed class CommitFailure : IOAuthPipelineObserver
    {
        public ValueTask BeforeCommitAsync(bool success, CancellationToken aborted) =>
            success ? ValueTask.FromException(new OAuthWorld.InjectedFailure()) : ValueTask.CompletedTask;
    }
}
