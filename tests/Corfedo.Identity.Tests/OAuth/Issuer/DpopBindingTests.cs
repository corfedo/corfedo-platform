using System.Security.Claims;
using Corfedo.Identity.OAuth.Issuer;
using OpenIddict.Abstractions;

namespace Corfedo.Identity.Tests.OAuth.Issuer;

[Trait("Category", "Unit")]
public sealed class DpopBindingTests
{
    [Fact]
    public void Absent_and_canonical_bindings_are_distinct_and_valid()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity());
        Assert.True(DpopBinding.TryRead(principal, out var missing));
        Assert.Null(missing);
        using var key = new DpopKey();
        DpopBinding.Set(principal, key.Thumbprint);
        Assert.True(DpopBinding.TryRead(principal, out var present));
        Assert.Equal(key.Thumbprint, present);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("not-json")]
    [InlineData("{\"jkt\":null}")]
    [InlineData("{\"jkt\":42}")]
    [InlineData("{\"jkt\":\"short\"}")]
    [InlineData("{\"jkt\":\"!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!\"}")]
    [InlineData("{\"jkt\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB\"}")]
    [InlineData("{\"jkt\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\",\"extra\":true}")]
    [InlineData("{\"jkt\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\",\"jkt\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"}")]
    public void Malformed_ambiguous_and_noncanonical_bindings_fail(string json)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(OpenIddictConstants.Claims.Confirmation, json)]));
        Assert.False(DpopBinding.TryRead(principal, out _));
    }

    [Fact]
    public void Multiple_confirmation_claims_fail()
    {
        using var key = new DpopKey();
        var principal = new ClaimsPrincipal(new ClaimsIdentity());
        DpopBinding.Set(principal, key.Thumbprint);
        ((ClaimsIdentity)principal.Identity!).AddClaim(principal.FindFirst(OpenIddictConstants.Claims.Confirmation)!);
        Assert.False(DpopBinding.TryRead(principal, out _));
    }
}
