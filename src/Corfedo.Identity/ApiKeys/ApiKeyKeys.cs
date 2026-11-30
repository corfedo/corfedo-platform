using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Identity.ApiKeys;

/// <summary>Validates public P-256 keys and assigns stable RFC 7638 key identifiers.</summary>
public static class ApiKeyKeys
{
    public static ApiKeyPublicKey ParsePublicKey(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var fields = document.RootElement.EnumerateObject().ToArray();
            if (fields.Length != 4 || fields.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != 4
                || fields.Any(x => x.Name is not ("kty" or "crv" or "x" or "y") || x.Value.ValueKind != JsonValueKind.String))
                throw InvalidKey();
            var key = new ApiKeyPublicKey
            {
                Kty = document.RootElement.GetProperty("kty").GetString()!, Crv = document.RootElement.GetProperty("crv").GetString()!,
                X = document.RootElement.GetProperty("x").GetString()!, Y = document.RootElement.GetProperty("y").GetString()!
            };
            _ = Parse([key]);
            return key;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        {
            throw InvalidKey();
        }
    }

    public static JsonWebKeySet Parse(IReadOnlyList<ApiKeyPublicKey> publicKeys)
    {
        if (publicKeys is null || publicKeys.Count is < 1 or > 2) throw InvalidKey();
        var keys = new JsonWebKeySet();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in publicKeys)
        {
            if (key is null || key.Kty != "EC" || key.Crv != "P-256") throw InvalidKey();
            try
            {
                var x = Coordinate(key.X);
                var y = Coordinate(key.Y);
                using var curve = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = x, Y = y } });
                var jwk = new JsonWebKey { Kty = key.Kty, Crv = key.Crv, X = key.X, Y = key.Y, Alg = SecurityAlgorithms.EcdsaSha256, Use = "sig" };
                jwk.Kid = Base64UrlEncoder.Encode(jwk.ComputeJwkThumbprint());
                if (!ids.Add(jwk.Kid)) throw InvalidKey();
                keys.Keys.Add(jwk);
            }
            catch (Exception error) when (error is ArgumentException or FormatException or CryptographicException)
            {
                throw InvalidKey();
            }
        }
        return keys;
    }

    private static byte[] Coordinate(string value)
    {
        if (value is null || value.Length != 43 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw InvalidKey();
        var bytes = Base64UrlEncoder.DecodeBytes(value);
        if (bytes.Length != 32 || Base64UrlEncoder.Encode(bytes) != value) throw InvalidKey();
        return bytes;
    }

    private static OperationFailure InvalidKey() => new(FailureCode.InvalidArgument, "Provide 1–2 distinct public EC P-256 keys with canonical coordinates.");

}
