using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Identity.ApiKeys;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Identity.Tests.ApiKeys;

[Trait("Category", "Unit")]
public sealed class ApiKeyKeysTests
{
    [Fact]
    public void A_canonical_public_P256_point_is_accepted()
    {
        var json = PublicKey();
        var key = ApiKeyKeys.ParsePublicKey(json);
        Assert.Equal("EC", key.Kty);
        Assert.Equal("P-256", key.Crv);
        Assert.Equal(43, key.X.Length);
        Assert.Equal(43, key.Y.Length);
        Assert.Equal(JsonNode.Parse(json)!["x"]!.GetValue<string>(), key.X);
    }

    [Theory]
    [InlineData("d")]
    [InlineData("k")]
    [InlineData("kid")]
    [InlineData("x5c")]
    [InlineData("unknown")]
    public void Private_material_and_fields_outside_the_public_contract_are_rejected_even_when_null(string member)
    {
        var document = JsonNode.Parse(PublicKey())!;
        document[member] = null;
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => ApiKeyKeys.ParsePublicKey(document.ToJsonString())).Code);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ApiKeyPublicKey>(document.ToJsonString(), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Theory]
    [InlineData("kty", "RSA")]
    [InlineData("crv", "P-384")]
    [InlineData("x", "")]
    [InlineData("y", "AA")]
    public void Unsupported_types_curves_and_coordinates_are_rejected(string member, string value)
    {
        var document = JsonNode.Parse(PublicKey())!;
        document[member] = value;
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => ApiKeyKeys.ParsePublicKey(document.ToJsonString())).Code);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":null,\"y\":1}")]
    public void Malformed_shapes_fail_closed(string json) =>
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => ApiKeyKeys.ParsePublicKey(json)).Code);

    [Fact]
    public void Duplicate_members_and_noncanonical_base64url_are_rejected()
    {
        var json = PublicKey();
        Assert.Throws<OperationFailure>(() => ApiKeyKeys.ParsePublicKey("{\"kty\":\"EC\"," + json[1..]));
        var document = JsonNode.Parse(json)!;
        document["x"] = document["x"]!.GetValue<string>() + "=";
        Assert.Throws<OperationFailure>(() => ApiKeyKeys.ParsePublicKey(document.ToJsonString()));
        document = JsonNode.Parse(json)!;
        var coordinate = document["x"]!.GetValue<string>();
        var alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        document["x"] = coordinate[..^1] + alphabet[alphabet.IndexOf(coordinate[^1]) | 1];
        Assert.Throws<OperationFailure>(() => ApiKeyKeys.ParsePublicKey(document.ToJsonString()));
    }

    private static string PublicKey()
    {
        using var curve = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var point = curve.ExportParameters(false).Q;
        return JsonSerializer.Serialize(new { kty = "EC", crv = "P-256", x = Base64UrlEncoder.Encode(point.X!), y = Base64UrlEncoder.Encode(point.Y!) });
    }
}
