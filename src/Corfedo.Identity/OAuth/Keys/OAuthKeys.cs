using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Configuration;

namespace Corfedo.Identity.OAuth.Keys;

/// <summary>
/// Loads operator-provided OAuth material from JWK Set files. Nothing is generated at startup: a missing or invalid file stops
/// the host, so every replica serves the same keys. The issuer reads one private set (`Identity:OAuth:KeySetFile`); validation roles read a
/// public verification set (`Identity:OAuth:VerificationKeySetFile`) and never receive private material. <see cref="NewIssuerSet"/> builds
/// the private set an operator stores for a new installation.
/// </summary>
public static class OAuthKeys
{
    private const int MaximumKeyFileBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static OAuthOptions LoadIssuer(IConfiguration configuration)
    {
        var options = new OAuthOptions();
        var set = Read(Required(configuration, "Identity:OAuth:KeySetFile"));
        var signing = new List<SecurityKey>();
        var encryption = new List<SecurityKey>();
        foreach (var key in set.Keys)
        {
            switch (key.Use)
            {
                case "sig": signing.Add(Signing(key, requirePrivate: true)); break;
                case "enc": encryption.Add(Encryption(key)); break;
                default: throw new InvalidOperationException($"OAuth key '{key.Kid}' requires use \"sig\" or \"enc\".");
            }
        }
        // The first key of each purpose signs or encrypts new tokens; later keys remain for verification and decryption while
        // previously issued credentials are still valid.
        options.SigningKeys = signing;
        options.EncryptionKeys = encryption;
        options.VerificationKeys = signing.Select(x => Public(x)).ToArray();
        RequireUniqueIdentifiers(set);
        options.ValidateIssuer();
        return options;
    }

    public static OAuthOptions LoadValidation(IConfiguration configuration)
    {
        var options = new OAuthOptions();
        var set = Read(Required(configuration, "Identity:OAuth:VerificationKeySetFile"));
        if (set.Keys.Any(x => x.Use != "sig")) throw new InvalidOperationException("The OAuth verification file may contain only signature verification keys.");
        options.VerificationKeys = set.Keys.Select(x => Signing(x, requirePrivate: false)).ToArray();
        RequireUniqueIdentifiers(set);
        options.ValidateValidationOnly();
        return options;
    }

    /// <summary>
    /// A new private set for the issuer: a P-256 signing key for ES256 (<c>signing-1</c>) and a 256-bit symmetric encryption key
    /// (<c>encryption-1</c>), both from the operating system's cryptographic random source.
    /// </summary>
    public static string NewIssuerSet()
    {
        using var signing = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = signing.ExportParameters(true);
        return JsonSerializer.Serialize(new
        {
            keys = new object[]
            {
                new
                {
                    kty = JsonWebAlgorithmsKeyTypes.EllipticCurve, crv = JsonWebKeyECTypes.P256, use = "sig", alg = SecurityAlgorithms.EcdsaSha256,
                    kid = "signing-1", x = Base64UrlEncoder.Encode(key.Q.X), y = Base64UrlEncoder.Encode(key.Q.Y), d = Base64UrlEncoder.Encode(key.D)
                },
                new { kty = JsonWebAlgorithmsKeyTypes.Octet, use = "enc", kid = "encryption-1", k = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32)) }
            }
        }, Indented);
    }

    /// <summary>Derives the public verification set for validation roles from the issuer's private set.</summary>
    public static string PublicSet(string privateSetJson)
    {
        var set = Parse(privateSetJson);
        var keys = set.Keys.Where(x => x.Use == "sig")
            .Select(x => JsonSerializer.SerializeToElement(JsonWebKeyConverter.ConvertFromSecurityKey(Public(Signing(x, requirePrivate: true)))))
            .ToArray();
        if (keys.Length == 0) throw new InvalidOperationException("The key set contains no signing keys.");
        return JsonSerializer.Serialize(new { keys = keys.Select(x => PublicProjection(x)).ToArray() }, Indented);
    }

    private static Dictionary<string, string> PublicProjection(JsonElement key)
    {
        var allowed = new[] { "kty", "kid", "n", "e", "crv", "x", "y" };
        var result = key.EnumerateObject().Where(x => allowed.Contains(x.Name) && x.Value.ValueKind == JsonValueKind.String).ToDictionary(x => x.Name, x => x.Value.GetString()!);
        result["use"] = "sig";
        return result;
    }

    private static string Required(IConfiguration configuration, string name) => configuration[name] is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"{name} is required.");

    private static JsonWebKeySet Read(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is 0 or > MaximumKeyFileBytes) throw new InvalidOperationException("The OAuth key file is missing, empty or too large.");
        return Parse(File.ReadAllText(path));
    }

    private static JsonWebKeySet Parse(string json)
    {
        JsonWebKeySet set;
        try
        {
            set = new JsonWebKeySet(json);
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            throw new InvalidOperationException("The OAuth key file is not a valid JWK Set.");
        }
        if (set.Keys.Count is < 1 or > 16) throw new InvalidOperationException("An OAuth key file requires 1–16 keys.");
        return set;
    }

    private static void RequireUniqueIdentifiers(JsonWebKeySet set)
    {
        var ids = set.Keys.Select(x => x.Kid).ToArray();
        if (ids.Any(string.IsNullOrEmpty) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new InvalidOperationException("Every OAuth key requires a unique key identifier.");
    }

    private static SecurityKey Signing(JsonWebKey key, bool requirePrivate)
    {
        if (key.Alg is { Length: > 0 } algorithm && algorithm is not (SecurityAlgorithms.RsaSha256 or SecurityAlgorithms.EcdsaSha256))
            throw new InvalidOperationException($"OAuth signing key '{key.Kid}' must use RS256 or ES256.");
        if (requirePrivate && !key.HasPrivateKey) throw new InvalidOperationException($"OAuth signing key '{key.Kid}' requires private material.");
        if (!requirePrivate && (key.HasPrivateKey || !string.IsNullOrEmpty(key.K)))
        {
            throw new InvalidOperationException("The OAuth verification file must contain public material only.");
        }

        switch (key.Kty)
        {
            case JsonWebAlgorithmsKeyTypes.RSA when key.N is { Length: >= 342 }:
                return new RsaSecurityKey(Rsa(key)) { KeyId = key.Kid };
            case JsonWebAlgorithmsKeyTypes.EllipticCurve when key.Crv == JsonWebKeyECTypes.P256:
                var parameters = new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    Q = new() { X = Base64UrlEncoder.DecodeBytes(key.X), Y = Base64UrlEncoder.DecodeBytes(key.Y) },
                    D = key.HasPrivateKey ? Base64UrlEncoder.DecodeBytes(key.D) : null
                };
                return new ECDsaSecurityKey(ECDsa.Create(parameters)) { KeyId = key.Kid };
            default: throw new InvalidOperationException($"OAuth signing key '{key.Kid}' must be RSA of at least 2048 bits or P-256.");
        }
    }

    private static SecurityKey Encryption(JsonWebKey key)
    {
        switch (key.Kty)
        {
            case JsonWebAlgorithmsKeyTypes.RSA when key.HasPrivateKey && key.N is { Length: >= 342 }:
                return new RsaSecurityKey(Rsa(key)) { KeyId = key.Kid };
            case JsonWebAlgorithmsKeyTypes.Octet when key.K is { Length: > 0 } && Base64UrlEncoder.DecodeBytes(key.K).Length >= 32:
                return new SymmetricSecurityKey(Base64UrlEncoder.DecodeBytes(key.K)) { KeyId = key.Kid };
            default:
                throw new InvalidOperationException(
                    $"OAuth encryption key '{key.Kid}' must be a private RSA key of at least 2048 bits or a symmetric key of at least 256 bits.");
        }
    }

    private static RSA Rsa(JsonWebKey key)
    {
        var parameters = new RSAParameters { Modulus = Base64UrlEncoder.DecodeBytes(key.N), Exponent = Base64UrlEncoder.DecodeBytes(key.E) };
        if (key.HasPrivateKey)
        {
            parameters.D = Base64UrlEncoder.DecodeBytes(key.D);
            parameters.P = Base64UrlEncoder.DecodeBytes(key.P);
            parameters.Q = Base64UrlEncoder.DecodeBytes(key.Q);
            parameters.DP = Base64UrlEncoder.DecodeBytes(key.DP);
            parameters.DQ = Base64UrlEncoder.DecodeBytes(key.DQ);
            parameters.InverseQ = Base64UrlEncoder.DecodeBytes(key.QI);
        }
        var rsa = RSA.Create();
        rsa.ImportParameters(parameters);
        return rsa;
    }

    private static SecurityKey Public(SecurityKey key) => key switch
    {
        RsaSecurityKey rsa => new RsaSecurityKey(rsa.Rsa?.ExportParameters(false) ?? rsa.Parameters) { KeyId = key.KeyId },
        ECDsaSecurityKey ec => new ECDsaSecurityKey(ECDsa.Create(ec.ECDsa.ExportParameters(false))) { KeyId = key.KeyId },
        _ => throw new InvalidOperationException("Only asymmetric signing keys have a public form.")
    };
}
