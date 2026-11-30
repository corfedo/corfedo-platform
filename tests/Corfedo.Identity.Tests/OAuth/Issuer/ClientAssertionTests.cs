using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Identity.Tests.OAuth.Issuer;

[Trait("Category", "Integration")]
public sealed class ClientAssertionTests : IAsyncLifetime
{
    private OAuthWorld _world = null!;
    private IssuerServer _issuer = null!;
    private HttpClient _client = null!;
    private readonly ApiKeySigningKey _firstKey = new(), _secondKey = new();
    private readonly DpopKey _proof = new();
    private string _first = "", _second = "";

    public async ValueTask InitializeAsync()
    {
        _world = await OAuthWorld.CreateAsync();
        var first = await ApiKeyWorld.CreateAsync(_world, "First", _world.Identity.Tenant, _firstKey);
        await ApiKeyWorld.ReplaceAsync(_world, first.ClientConnectionId, [_firstKey.Private.KeyId!], _secondKey);
        _first = first.ClientId;
        _second = (await ApiKeyWorld.CreateAsync(_world, "Second", _world.Identity.Tenant, _firstKey)).ClientId;
        _issuer = await _world.StartIssuerAsync();
        _client = _issuer.Client();
    }

    public async ValueTask DisposeAsync() { _client.Dispose(); _firstKey.Dispose(); _secondKey.Dispose(); _proof.Dispose(); await _world.DisposeAsync(); }

    private Task<TokenResult> PostAsync(string assertion, string? client = null) => OAuthClient.AssertionAsync(_client, client ?? _first, assertion, proofKey: _proof);

    [Fact]
    public async Task Issuer_audience_ES256_assertions_with_both_registered_keys_are_accepted()
    {
        Assert.True((await PostAsync(_firstKey.Assertion(_first))).Succeeded);
        Assert.True((await PostAsync(_secondKey.Assertion(_first))).Succeeded);
    }

    [Fact]
    public async Task Disallowed_algorithms_wrong_audience_and_tampering_are_rejected()
    {
        using var ec = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var other = new ECDsaSecurityKey(ec) { KeyId = _firstKey.Private.KeyId };
        Assert.NotNull((await PostAsync(OAuthClient.Assertion(_firstKey.Private, SecurityAlgorithms.EcdsaSha512, _first))).Error);
        Assert.NotNull((await PostAsync(OAuthClient.Assertion(_firstKey.Private, SecurityAlgorithms.EcdsaSha256, _first, audience: OAuthWorld.IssuerUri + "oauth/token"))).Error);
        Assert.NotNull((await PostAsync(OAuthClient.Assertion(other, SecurityAlgorithms.EcdsaSha256, _first))).Error);
        var jwt = _firstKey.Assertion(_first);
        var start = jwt.LastIndexOf('.') + 1;
        Assert.NotNull((await PostAsync(jwt[..start] + (jwt[start] == 'A' ? 'B' : 'A') + jwt[(start + 1)..])).Error);
        // A key ID alone never authenticates a different registered client.
        Assert.NotNull((await PostAsync(_secondKey.Assertion(_second), _second)).Error);
    }

    [Fact]
    public async Task Required_claims_and_the_time_window_are_enforced_at_their_exact_boundaries()
    {
        Assert.Equal("invalid_client", (await PostAsync(_firstKey.Assertion(_first, omitJti: true))).Error);
        Assert.Equal("invalid_client", (await PostAsync(_firstKey.Assertion(_first, jti: new string('x', 129)))).Error);
        Assert.True((await PostAsync(_firstKey.Assertion(_first, jti: new string('y', 128)))).Succeeded);
        Assert.Equal("invalid_client", (await PostAsync(_firstKey.Assertion(_first, lifetime: TimeSpan.FromSeconds(600)))).Error);
        Assert.Equal("invalid_client", (await PostAsync(_firstKey.Assertion(_first, issued: TimeSpan.FromSeconds(120)))).Error);
        Assert.Equal("invalid_client", (await PostAsync(_firstKey.Assertion(_first, issued: TimeSpan.FromSeconds(-200), lifetime: TimeSpan.FromSeconds(30)))).Error);
        // Expired inside the framework's clock-skew window.
        Assert.Equal("invalid_client", (await PostAsync(_firstKey.Assertion(_first, issued: TimeSpan.FromSeconds(-80), lifetime: TimeSpan.FromSeconds(60)))).Error);
        Assert.True((await PostAsync(_firstKey.Assertion(_first, issued: TimeSpan.FromSeconds(-45), lifetime: TimeSpan.FromSeconds(60)))).Succeeded);
    }

    [Fact]
    public async Task One_assertion_is_consumed_once_across_replicas_and_restarts_but_other_clients_may_reuse_a_jti()
    {
        var second = await _world.StartIssuerAsync();
        using var other = second.Client();
        var assertion = _firstKey.Assertion(_first);
        var results = await Task.WhenAll(OAuthClient.AssertionAsync(_client, _first, assertion, proofKey: _proof), OAuthClient.AssertionAsync(other, _first, assertion, proofKey: _proof));
        Assert.Single(results, x => x.Succeeded);
        Assert.Single(results, x => x.Error == "invalid_client");
        await second.DisposeAsync();
        var restarted = await _world.StartIssuerAsync();
        using var again = restarted.Client();
        Assert.Equal("invalid_client", (await OAuthClient.AssertionAsync(again, _first, assertion, proofKey: _proof)).Error);
        var shared = Guid.NewGuid().ToString("N");
        Assert.True((await PostAsync(_firstKey.Assertion(_first, jti: shared))).Succeeded);
        Assert.True((await PostAsync(_firstKey.Assertion(_second, jti: shared), _second)).Succeeded);
        await using var db = _world.Identity.SystemDb();
        Assert.Equal(2, await db.ClientAssertionUses.IgnoreQueryFilters().CountAsync(x => x.Jti == shared, cancellationToken: TestContext.Current.CancellationToken));
    }
}
