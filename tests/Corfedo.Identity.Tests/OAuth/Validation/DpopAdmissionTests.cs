using System.Security.Claims;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Identity.OAuth;
using Corfedo.Identity.OAuth.Issuer;
using Corfedo.Identity.OAuth.Validation;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Identity.Tests.OAuth.Validation;

[Trait("Category", "Unit")]
public sealed class DpopAdmissionTests
{
    private static readonly Uri Endpoint = new(OAuthWorld.IssuerUri, "api/v1/connection");
    private const string Token = "a-resource-token";

    private static DefaultHttpContext Request(string proof)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "GET";
        http.Request.Path = Endpoint.AbsolutePath;
        http.Request.Headers.Authorization = "DPoP " + Token;
        http.Request.Headers["DPoP"] = proof;
        return http;
    }

    private static ClaimsPrincipal Principal(DpopKey key)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity());
        DpopBinding.Set(principal, key.Thumbprint);
        return principal;
    }

    [Fact]
    public async Task Concurrent_identical_proofs_have_exactly_one_winner()
    {
        using var key = new DpopKey();
        var admission = new DpopAdmission(new OAuthSettings(), TimeProvider.System);
        var proof = key.Proof("GET", Endpoint, Token);
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            var http = Request(proof);
            try { await admission.ValidateAsync(http, Principal(key), new() { Kind = ClientConnectionKind.ApiKey }, OAuthWorld.IssuerUri); return true; }
            catch (OperationFailure error)
            {
                Assert.Equal(FailureCode.Unauthenticated, error.Code);
                Assert.Equal("invalid_dpop_proof", http.Features.Get<DpopAdmissionFailure>()!.Error);
                return false;
            }
        })));
        Assert.Single(outcomes, x => x);
    }

    [Theory]
    [InlineData(ClientConnectionKind.ApiKey, false)]
    [InlineData(ClientConnectionKind.Interactive, true)]
    public async Task A_connection_requiring_binding_rejects_an_unbound_bearer_token(ClientConnectionKind kind, bool bound)
    {
        using var key = new DpopKey();
        var context = Request(key.Proof("GET", Endpoint, Token));
        context.Request.Headers.Authorization = "Bearer " + Token;
        var admission = new DpopAdmission(new OAuthSettings(), TimeProvider.System);
        await Assert.ThrowsAsync<OperationFailure>(async () => await admission.ValidateAsync(context, new(new ClaimsIdentity()),
            new() { Kind = kind, DpopJkt = bound ? key.Thumbprint : null }, OAuthWorld.IssuerUri));
        Assert.Equal("invalid_token", context.Features.Get<DpopAdmissionFailure>()!.Error);
    }

    [Fact]
    public async Task Interactive_binding_must_match_the_current_connection()
    {
        using var key = new DpopKey();
        using var other = new DpopKey();
        var context = Request(key.Proof("GET", Endpoint, Token));
        var admission = new DpopAdmission(new OAuthSettings(), TimeProvider.System);
        await Assert.ThrowsAsync<OperationFailure>(async () => await admission.ValidateAsync(context, Principal(key),
            new() { Kind = ClientConnectionKind.Interactive, DpopJkt = other.Thumbprint }, OAuthWorld.IssuerUri));
        Assert.Equal("invalid_token", context.Features.Get<DpopAdmissionFailure>()!.Error);
    }

    [Fact]
    public async Task Capacity_never_evicts_live_entries_and_expiry_reclaims_space()
    {
        using var key = new DpopKey();
        var time = new OffsetTime(TimeSpan.Zero);
        var options = new OAuthSettings { Dpop = new() { ResourceReplayCacheEntries = 1000 } };
        var admission = new DpopAdmission(options, time);
        var connection = new ClientConnection { Kind = ClientConnectionKind.ApiKey };
        var principal = Principal(key);
        var first = key.Proof("GET", Endpoint, Token, issuedAt: time.GetUtcNow());
        await admission.ValidateAsync(Request(first), principal, connection, OAuthWorld.IssuerUri);
        for (var i = 1; i < options.Dpop.ResourceReplayCacheEntries; i++)
            await admission.ValidateAsync(Request(key.Proof("GET", Endpoint, Token, issuedAt: time.GetUtcNow())), principal, connection, OAuthWorld.IssuerUri);
        Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await admission.ValidateAsync(Request(key.Proof("GET", Endpoint, Token)), principal, connection, OAuthWorld.IssuerUri))).Code);
        var replay = Request(first);
        Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await admission.ValidateAsync(replay, principal, connection, OAuthWorld.IssuerUri))).Code);
        Assert.Equal("invalid_dpop_proof", replay.Features.Get<DpopAdmissionFailure>()!.Error);
        time.Offset = options.Dpop.ProofMaximumAge + options.Dpop.ProofMaximumFutureSkew + TimeSpan.FromSeconds(1);
        await admission.ValidateAsync(Request(key.Proof("GET", Endpoint, Token, issuedAt: time.GetUtcNow())), principal, connection, OAuthWorld.IssuerUri);
        Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await admission.ValidateAsync(Request(first), principal, connection, OAuthWorld.IssuerUri))).Code);
    }

    [Theory]
    [InlineData("DPoP token", "DPoP", "token")]
    [InlineData("dPoP token", "DPoP", "token")]
    [InlineData("bearer token", "Bearer", "token")]
    [InlineData("DPoP", null, null)]
    [InlineData("DPoP ", null, null)]
    [InlineData("DPoP token other", null, null)]
    [InlineData("DPoP  token", null, null)]
    public void Extraction_requires_one_complete_credential(string value, string? scheme, string? token)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = value;
        var credential = DpopAdmission.Extract(context.Request);
        Assert.Equal(scheme, credential.Scheme);
        Assert.Equal(token, credential.AccessToken);
        context.Request.Headers.Authorization = new Microsoft.Extensions.Primitives.StringValues([value, value]);
        Assert.Null(DpopAdmission.Extract(context.Request).Scheme);
    }
}
