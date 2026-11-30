using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Identity.OAuth;
using Corfedo.Identity.OAuth.Issuer;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Identity.Tests.OAuth.Issuer;

[Trait("Category", "Unit")]
public sealed class DpopProofTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly Uri Endpoint = new("https://api.test/api/v1/connection");
    private static readonly DpopLimits Limits = new();

    [Theory]
    [InlineData(null)]
    [InlineData("access.token.value")]
    public async Task Valid_ES256_proof_returns_its_public_key_thumbprint_and_replay_identity(string? token)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (header, payload) = Claims(key, token);
        var proof = await Validate(Sign(key, header, payload), token);
        Assert.NotNull(proof);
        Assert.Equal("proof-id", proof.Jti);
        Assert.Equal(Now, proof.IssuedAt);
        var jwk = new JsonWebKey(header["jwk"]!.ToJsonString());
        Assert.Equal(Base64UrlEncoder.Encode(jwk.ComputeJwkThumbprint()), proof.Jkt);
    }

    [Theory]
    [InlineData("typ-missing")]
    [InlineData("typ-wrong")]
    [InlineData("typ-case")]
    [InlineData("alg-missing")]
    [InlineData("alg-rsa")]
    [InlineData("alg-none")]
    [InlineData("jwk-missing")]
    [InlineData("jwk-rsa")]
    [InlineData("jwk-curve")]
    [InlineData("jwk-private")]
    [InlineData("jwk-private-null")]
    [InlineData("jwk-x-missing")]
    [InlineData("jwk-y-short")]
    [InlineData("jwk-x-padding")]
    [InlineData("jwk-point")]
    [InlineData("jti-missing")]
    [InlineData("jti-empty")]
    [InlineData("jti-long")]
    [InlineData("jti-number")]
    [InlineData("htm-missing")]
    [InlineData("htm-wrong")]
    [InlineData("htm-case")]
    [InlineData("htu-missing")]
    [InlineData("htu-relative")]
    [InlineData("htu-host")]
    [InlineData("htu-scheme")]
    [InlineData("htu-port")]
    [InlineData("htu-path")]
    [InlineData("htu-query")]
    [InlineData("htu-fragment")]
    [InlineData("htu-userinfo")]
    [InlineData("iat-missing")]
    [InlineData("iat-past")]
    [InlineData("iat-future")]
    [InlineData("iat-string")]
    [InlineData("iat-range")]
    public async Task Header_and_claim_rules_reject_signed_but_invalid_proofs(string fault)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (header, payload) = Claims(key, null);
        switch (fault)
        {
            case "typ-missing": header.Remove("typ"); break;
            case "typ-wrong": header["typ"] = "JWT"; break;
            case "typ-case": header["typ"] = "DPoP+JWT"; break;
            case "alg-missing": header.Remove("alg"); break;
            case "alg-rsa": header["alg"] = "RS256"; break;
            case "alg-none": header["alg"] = "none"; break;
            case "jwk-missing": header.Remove("jwk"); break;
            case "jwk-rsa": header["jwk"]!["kty"] = "RSA"; break;
            case "jwk-curve": header["jwk"]!["crv"] = "P-384"; break;
            case "jwk-private": header["jwk"]!["d"] = Base64UrlEncoder.Encode(key.ExportParameters(true).D!); break;
            case "jwk-private-null": header["jwk"]!["d"] = null; break;
            case "jwk-x-missing": header["jwk"]!.AsObject().Remove("x"); break;
            case "jwk-y-short": header["jwk"]!["y"] = "YQ"; break;
            case "jwk-x-padding": header["jwk"]!["x"] = header["jwk"]!["x"]!.GetValue<string>() + "="; break;
            case "jwk-point": header["jwk"]!["y"] = new string('A', 43); break;
            case "jti-missing": payload.Remove("jti"); break;
            case "jti-empty": payload["jti"] = ""; break;
            case "jti-long": payload["jti"] = new string('a', 129); break;
            case "jti-number": payload["jti"] = 42; break;
            case "htm-missing": payload.Remove("htm"); break;
            case "htm-wrong": payload["htm"] = "POST"; break;
            case "htm-case": payload["htm"] = "get"; break;
            case "htu-missing": payload.Remove("htu"); break;
            case "htu-relative": payload["htu"] = "/api/v1/connection"; break;
            case "htu-host": payload["htu"] = "https://forged.test/api/v1/connection"; break;
            case "htu-scheme": payload["htu"] = "http://api.test/api/v1/connection"; break;
            case "htu-port": payload["htu"] = "https://api.test:444/api/v1/connection"; break;
            case "htu-path": payload["htu"] = "https://api.test/API/v1/connection"; break;
            case "htu-query": payload["htu"] = Endpoint + "?q=one"; break;
            case "htu-fragment": payload["htu"] = Endpoint + "#one"; break;
            case "htu-userinfo": payload["htu"] = "https://user@api.test/api/v1/connection"; break;
            case "iat-missing": payload.Remove("iat"); break;
            case "iat-past": payload["iat"] = (Now - Limits.ProofMaximumAge).ToUnixTimeSeconds() - 1; break;
            case "iat-future": payload["iat"] = (Now + Limits.ProofMaximumFutureSkew).ToUnixTimeSeconds() + 1; break;
            case "iat-string": payload["iat"] = Now.ToUnixTimeSeconds().ToString(); break;
            case "iat-range": payload["iat"] = long.MaxValue; break;
            default: throw new InvalidOperationException(fault);
        }
        Assert.Null(await Validate(Sign(key, header, payload), null));
    }

    [Fact]
    public async Task Fractional_numeric_date_retains_its_precision_for_time_validation()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (header, payload) = Claims(key, null);
        payload["iat"] = Now.ToUnixTimeSeconds() + 0.5;
        var proof = await Validate(Sign(key, header, payload), null);
        Assert.NotNull(proof);
        Assert.Equal(Now.AddMilliseconds(500), proof.IssuedAt);
        payload["iat"] = Now.ToUnixTimeSeconds() + 5.5;
        Assert.Null(await Validate(Sign(key, header, payload), null));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(128)]
    public async Task Replay_identifier_accepts_its_length_boundaries(int length)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (header, payload) = Claims(key, null);
        payload["jti"] = new string('a', length);
        Assert.NotNull(await Validate(Sign(key, header, payload), null));
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(5)]
    public async Task Proof_accepts_inclusive_time_boundaries(int offset)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (header, payload) = Claims(key, null);
        payload["iat"] = Now.AddSeconds(offset).ToUnixTimeSeconds();
        Assert.NotNull(await Validate(Sign(key, header, payload), null));
    }

    [Fact]
    public async Task Htu_normalizes_scheme_host_and_default_port()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (header, payload) = Claims(key, null);
        payload["htu"] = "HTTPS://API.TEST:443/api/v1/connection";
        Assert.NotNull(await Validate(Sign(key, header, payload), null));
    }

    [Fact]
    public async Task Optional_header_key_identifiers_and_certificates_do_not_replace_the_jwk()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (header, payload) = Claims(key, null);
        header["kid"] = "untrusted";
        header["jwk"]!["kid"] = "untrusted";
        header["jwk"]!["x5c"] = new JsonArray("untrusted");
        Assert.NotNull(await Validate(Sign(key, header, payload), null));
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Null(await Validate(Sign(other, header, payload), null));
    }

    [Fact]
    public async Task Ath_is_forbidden_at_token_endpoint_and_required_for_the_exact_resource_token()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (header, payload) = Claims(key, "access.token.value");
        Assert.Equal(Base64UrlEncoder.Encode(SHA256.HashData("access.token.value"u8)), payload["ath"]!.GetValue<string>());
        var compact = Sign(key, header, payload);
        Assert.Null(await Validate(compact, null));
        Assert.Null(await Validate(compact, "other.token.value"));
        payload.Remove("ath");
        Assert.Null(await Validate(Sign(key, header, payload), "access.token.value"));
        payload["ath"] = 42;
        Assert.Null(await Validate(Sign(key, header, payload), "access.token.value"));
    }

    [Fact]
    public async Task Corrupted_signature_and_unsigned_proofs_fail()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (header, payload) = Claims(key, null);
        var parts = Sign(key, header, payload).Split('.');
        var signature = Base64UrlEncoder.DecodeBytes(parts[2]); signature[0] ^= 1;
        Assert.Null(await Validate(parts[0] + "." + parts[1] + "." + Base64UrlEncoder.Encode(signature), null));
        Assert.Null(await Validate(parts[0] + "." + parts[1] + ".", null));
    }

    [Fact]
    public async Task Exactly_one_compact_header_within_four_KiB_is_required()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (header, payload) = Claims(key, null);
        var valid = Sign(key, header, payload);
        Assert.Null(await DpopProof.ValidateAsync([], "GET", Endpoint, null, Now, Limits));
        Assert.Null(await DpopProof.ValidateAsync([valid, valid], "GET", Endpoint, null, Now, Limits));
        foreach (var invalid in new[] { "", "invalid", "a.b", "a.b.c.d", valid + "," + valid, " " + valid, "@.a.a", "a.a.a", new string('a', 4097) })
            Assert.Null(await Validate(invalid, null));
        payload["padding"] = new string('a', 4000);
        Assert.Null(await Validate(Sign(key, header, payload), null));
    }

    [Fact]
    public async Task Duplicate_fields_in_signed_header_or_claims_fail_closed()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (header, payload) = Claims(key, null);
        var duplicateHeader = "{\"typ\":\"JWT\"," + header.ToJsonString()[1..];
        Assert.Null(await Validate(SignJson(key, duplicateHeader, payload.ToJsonString()), null));
        var duplicatePayload = "{\"jti\":\"other\"," + payload.ToJsonString()[1..];
        Assert.Null(await Validate(SignJson(key, header.ToJsonString(), duplicatePayload), null));
    }

    private static ValueTask<DpopProof.Validated?> Validate(string compact, string? token) =>
        DpopProof.ValidateAsync([compact], "GET", Endpoint, token, Now, Limits);

    private static (JsonObject Header, JsonObject Payload) Claims(ECDsa key, string? token)
    {
        var parameters = key.ExportParameters(false);
        var header = new JsonObject { ["typ"] = "dpop+jwt", ["alg"] = "ES256", ["jwk"] = new JsonObject
        { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = Base64UrlEncoder.Encode(parameters.Q.X!), ["y"] = Base64UrlEncoder.Encode(parameters.Q.Y!) } };
        var payload = new JsonObject { ["jti"] = "proof-id", ["htm"] = "GET", ["htu"] = Endpoint.AbsoluteUri, ["iat"] = Now.ToUnixTimeSeconds() };
        if (token is not null) payload["ath"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
        return (header, payload);
    }

    private static string Sign(ECDsa key, JsonObject header, JsonObject payload) => SignJson(key, header.ToJsonString(), payload.ToJsonString());
    private static string SignJson(ECDsa key, string header, string payload)
    {
        var signed = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(header)) + "." + Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(payload));
        return signed + "." + Base64UrlEncoder.Encode(key.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }
}
