using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Testing.Identity;

/// <summary>Builds operator-style JWK Set files for the key-loading tests.</summary>
public static class OAuthKeyFiles
{
    public static Dictionary<string, object?> Signing(string kid, int bits = 2048, string? alg = null, bool includePrivate = true)
    {
        using var rsa = RSA.Create(bits);
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(rsa.ExportParameters(includePrivate)) { KeyId = kid });
        return Member(jwk, "sig", alg);
    }

    public static Dictionary<string, object?> SigningEc(string kid)
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Member(JsonWebKeyConverter.ConvertFromECDsaSecurityKey(new ECDsaSecurityKey(ec) { KeyId = kid }), "sig", null);
    }

    public static Dictionary<string, object?> Encryption(string kid, int bits = 2048)
    {
        using var rsa = RSA.Create(bits);
        return Member(JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(rsa.ExportParameters(true)) { KeyId = kid }), "enc", null);
    }

    public static Dictionary<string, object?> Symmetric(string kid, int bytes) => new()
    {
        ["kty"] = "oct", ["kid"] = kid, ["use"] = "enc", ["k"] = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(bytes))
    };

    public static string Set(params Dictionary<string, object?>[] keys) => JsonSerializer.Serialize(new { keys });

    public static string Write(string directory, string name, string json)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, json);
        return path;
    }

    private static Dictionary<string, object?> Member(JsonWebKey jwk, string use, string? alg)
    {
        var members = new Dictionary<string, object?> { ["use"] = use };
        if (alg is not null) members["alg"] = alg;
        foreach (var (name, value) in new Dictionary<string, string?>
            { ["kty"] = jwk.Kty, ["kid"] = jwk.Kid, ["n"] = jwk.N, ["e"] = jwk.E, ["d"] = jwk.D, ["p"] = jwk.P, ["q"] = jwk.Q, ["dp"] = jwk.DP,
              ["dq"] = jwk.DQ, ["qi"] = jwk.QI, ["crv"] = jwk.Crv, ["x"] = jwk.X, ["y"] = jwk.Y })
            if (!string.IsNullOrEmpty(value)) members[name] = value;
        return members;
    }
}
