using System.Text;
using Corfedo.Contracts.Access;
using Corfedo.Data.Entities.Identity;
using Corfedo.Identity.SignIn;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Identity.Tests.SignIn;

/// <summary>Reading the groups claim from validated ID tokens.</summary>
[Trait("Category", "Unit")]
public sealed class OidcTrustConfigurationTests
{
    private static readonly SymmetricSecurityKey Key = new(Encoding.UTF8.GetBytes(new string('k', 64)));

    [Fact]
    public async Task A_string_list_or_single_string_gives_distinct_values()
    {
        Assert.Equal(["ai-visitors", "engineering"], Read(await TokenAsync(new() { ["groups"] = new[] { "ai-visitors", "engineering", "ai-visitors" } }))!.Values);
        Assert.Equal(["engineering"], Read(await TokenAsync(new() { ["groups"] = "engineering" }))!.Values);
        // An empty list is a valid empty list, whatever absence means.
        var empty = Read(await TokenAsync(new() { ["groups"] = Array.Empty<string>() }), SignInGroupsAbsence.Error)!;
        Assert.Equal(([], null), (empty.Values, empty.Error));
    }

    [Fact]
    public async Task An_absent_claim_means_no_groups_or_an_error_as_configured_and_no_groups_claim_reads_nothing()
    {
        var token = await TokenAsync([]);
        Assert.Equal([], Read(token, SignInGroupsAbsence.NoGroups)!.Values);
        Assert.Equal(AccessGroupsError.Missing, Read(token, SignInGroupsAbsence.Error)!.Error);
        Assert.Equal([], Read(await TokenAsync(new() { ["groups"] = null!, ["hasgroups"] = false }), SignInGroupsAbsence.NoGroups)!.Values);
        Assert.Null(Configuration(null, null).GroupClaim(await TokenAsync(new() { ["groups"] = new[] { "engineering" } })));
    }

    [Fact]
    public async Task Overage_is_an_error_never_an_empty_list()
    {
        // Entra names the groups claim in _claim_names, with a source to call instead, when the person has too many groups.
        var named = await TokenAsync(new()
        {
            ["_claim_names"] = new Dictionary<string, object> { ["groups"] = "src1" },
            ["_claim_sources"] = new Dictionary<string, object> { ["src1"] = new Dictionary<string, object> { ["endpoint"] = "https://graph.example.test" } }
        });
        Assert.Equal(AccessGroupsError.Overage, Read(named, SignInGroupsAbsence.NoGroups)!.Error);
        Assert.Equal(AccessGroupsError.Overage, Read(await TokenAsync(new() { ["hasgroups"] = true }), SignInGroupsAbsence.NoGroups)!.Error);
        // _claim_names for another claim does not affect the groups claim.
        Assert.Equal(["a"], Read(await TokenAsync(new()
        {
            ["groups"] = new[] { "a" }, ["_claim_names"] = new Dictionary<string, object> { ["roles"] = "src1" }
        }))!.Values);
    }

    [Fact]
    public async Task Values_that_are_not_bounded_strings_are_malformed()
    {
        Assert.Equal(AccessGroupsError.Malformed, Read(await TokenAsync(new() { ["groups"] = new object[] { "a", 7 } }))!.Error);
        Assert.Equal(AccessGroupsError.Malformed, Read(await TokenAsync(new() { ["groups"] = new object[] { new Dictionary<string, object> { ["id"] = "a" } } }))!.Error);
        Assert.Equal(AccessGroupsError.Malformed, Read(await TokenAsync(new() { ["groups"] = new[] { "" } }))!.Error);
        Assert.Equal(AccessGroupsError.Malformed, Read(await TokenAsync(new() { ["groups"] = new[] { new string('x', SignInRules.MaximumGroupValueBytes + 1) } }))!.Error);
        Assert.Single(Read(await TokenAsync(new() { ["groups"] = new[] { new string('x', SignInRules.MaximumGroupValueBytes) } }))!.Values!);
        var many = Enumerable.Range(0, SignInRules.MaximumGroupValues + 1).Select(x => $"g{x}").ToArray();
        Assert.Equal(AccessGroupsError.Malformed, Read(await TokenAsync(new() { ["groups"] = many }))!.Error);
        Assert.Equal(SignInRules.MaximumGroupValues, Read(await TokenAsync(new() { ["groups"] = many[..^1] }))!.Values!.Count);
    }

    private static SignInGroupClaim? Read(JsonWebToken token, SignInGroupsAbsence absence = SignInGroupsAbsence.Error) =>
        Configuration("groups", absence).GroupClaim(token);

    private static OidcTrustConfiguration Configuration(string? claim, SignInGroupsAbsence? absence) => new()
    {
        ConnectionId = Guid.NewGuid(), Revision = 1, Name = "Sign in", Issuer = "https://issuer.example.test", ClientId = "web", ClientSecret = "secret",
        Scopes = ["openid"], GroupsClaim = claim, GroupsClaimAbsent = absence
    };

    // The OIDC sign-in reads the groups claim from the ID token it validated.
    private static async Task<JsonWebToken> TokenAsync(Dictionary<string, object> claims)
    {
        var handler = new JsonWebTokenHandler { MapInboundClaims = false };
        claims["sub"] = "subject";
        var token = handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://issuer.example.test", Audience = "web", Expires = DateTime.UtcNow.AddMinutes(5), Claims = claims,
            SigningCredentials = new(Key, SecurityAlgorithms.HmacSha256)
        });
        var result = await handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = "https://issuer.example.test", ValidAudience = "web", IssuerSigningKey = Key
        });
        Assert.True(result.IsValid, result.Exception?.Message);
        return (JsonWebToken)result.SecurityToken;
    }
}
