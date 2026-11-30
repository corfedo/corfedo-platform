using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Runtime.Security;

/// <summary>
/// The workload token of a remote call (<c>corfedo-workload</c> header): a compact JWS of type <c>corfedo-workload+jwt</c>, signed with the
/// caller's workload key (<c>ES256</c> or <c>RS256</c>), whose <c>x5c</c> carries the workload certificate and its intermediates, never the
/// root. Its claims are the caller's SPIFFE ID (<c>sub</c>), the destination owner (<c>aud</c>), the caller role (<c>corfedo_role</c>) and a
/// lifetime of at most <see cref="Lifetime"/> that ends no later than the certificate.
/// </summary>
public static class WorkloadTokens
{
    public const string Type = "corfedo-workload+jwt";
    public const string RoleClaim = "corfedo_role";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private static readonly JsonWebTokenHandler Handler = new() { SetDefaultTimesOnTokenCreation = false };
    // Keys are short-lived objects, so signature providers are not cached by key.
    internal static readonly CryptoProviderFactory Providers = new() { CacheSignatureProviders = false };

    /// <summary>The signing algorithm of the certificate's key: <c>ES256</c> for a P-256 key, <c>RS256</c> for an RSA key, otherwise null.</summary>
    public static string? Algorithm(X509Certificate2 certificate)
    {
        using var ec = certificate.GetECDsaPublicKey();
        if (ec is not null)
            return ec.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value ? SecurityAlgorithms.EcdsaSha256 : null;
        using var rsa = certificate.GetRSAPublicKey();
        return rsa is not null ? SecurityAlgorithms.RsaSha256 : null;
    }

    /// <summary>The expiry of a token of <paramref name="identity"/> issued at <paramref name="now"/>: <see cref="Lifetime"/> later, at most the certificate's end.</summary>
    public static DateTimeOffset Expiry(WorkloadIdentity identity, DateTimeOffset now) => now + Lifetime < identity.NotAfter ? now + Lifetime : identity.NotAfter;

    /// <summary>A token for <paramref name="role"/> calling <paramref name="owner"/>, issued at <paramref name="now"/>, expiring at <see cref="Expiry"/>.</summary>
    public static string Create(WorkloadIdentity identity, PlatformRole role, PlatformRole owner, DateTimeOffset now)
    {
        var expires = Expiry(identity, now);
        var algorithm = Algorithm(identity.Certificate)!;
        using AsymmetricAlgorithm signer = algorithm == SecurityAlgorithms.EcdsaSha256 ? identity.Certificate.GetECDsaPrivateKey()!
            : identity.Certificate.GetRSAPrivateKey()!;
        SecurityKey key = signer is ECDsa ec ? new ECDsaSecurityKey(ec) : new RsaSecurityKey((RSA)signer);
        key.CryptoProviderFactory = Providers;
        return Handler.CreateToken(new SecurityTokenDescriptor
        {
            TokenType = Type,
            SigningCredentials = new SigningCredentials(key, algorithm),
            AdditionalHeaderClaims = new Dictionary<string, object>
            {
                ["x5c"] = identity.Intermediates.Prepend(identity.Certificate).Select(certificate => Convert.ToBase64String(certificate.RawData)).ToArray()
            },
            Claims = new Dictionary<string, object> { [JwtRegisteredClaimNames.Sub] = identity.SpiffeId, [RoleClaim] = PlatformRoles.Name(role) },
            Audience = SpiffeIds.Owner(identity.TrustDomain, owner),
            IssuedAt = now.UtcDateTime,
            Expires = expires.UtcDateTime
        });
    }
}

/// <summary>A workload token that passed validation: its caller's profile and role, its audience, its leaf certificate and its expiry.</summary>
public sealed record ValidatedWorkloadToken
{
    public required string Profile { get; init; }
    public required PlatformRole Role { get; init; }
    /// <summary>The <c>aud</c> claim, the SPIFFE ID of the destination owner.</summary>
    public required string Audience { get; init; }
    public required X509Certificate2 Certificate { get; init; }
    /// <summary>The intermediates after the leaf in <c>x5c</c>.</summary>
    public required IReadOnlyList<X509Certificate2> Intermediates { get; init; }
    public required string CertificateSha256 { get; init; }
    public required DateTimeOffset Expires { get; init; }
    public DateTimeOffset NotAfter => new(Certificate.NotAfter.ToUniversalTime());
}

/// <summary>
/// Validates workload tokens in the order of the workload authentication rules, before the request body is read:
/// <list type="number">
/// <item>at most <see cref="MaximumBytes"/>, with at most <see cref="MaximumChain"/> <c>x5c</c> certificates of at most
/// <see cref="MaximumCertificateBytes"/> each, checked before they are decoded; a compact JWS of the workload type with an allowed algorithm;
/// keys come only from <c>x5c</c>;</item>
/// <item>the <c>x5c</c> chain builds to the current CA bundle for client authentication, the leaf valid now and within the leaf rules;</item>
/// <item>the leaf's single SPIFFE ID names a declared profile in the trust domain;</item>
/// <item>the signature verifies with the leaf's key;</item>
/// <item><c>sub</c> is the leaf's ID, <c>aud</c> the invoked owner, <c>iat</c> not in the future and <c>exp</c> not past, both within the
/// clock skew, a lifetime of at most <see cref="WorkloadTokens.Lifetime"/>, and <c>exp</c> within the leaf's validity;</item>
/// <item><c>corfedo_role</c> is a sending role of the profile.</item>
/// </list>
/// The connection binding is the caller's to check. Only tokens it admitted are cached (<see cref="WorkloadTokenCache"/>).
/// </summary>
public sealed class WorkloadTokenValidator(WorkloadCredentials credentials, IReadOnlyDictionary<string, IReadOnlyList<PlatformRole>> profiles,
    InvocationLifetimeOptions lifetime, TimeProvider time)
{
    public const int MaximumBytes = 8 * 1024, MaximumChain = 4, MaximumCertificateBytes = 4 * 1024;
    private static readonly JsonWebTokenHandler Handler = new();
    // The base64 length of a certificate of MaximumCertificateBytes.
    private const int MaximumCertificateText = (MaximumCertificateBytes + 2) / 3 * 4;

    public async ValueTask<ValidatedWorkloadToken> ValidateAsync(string? token, PlatformRole owner)
    {
        if (token is null || token.Length > MaximumBytes)
            throw Rejected("The workload token is missing or too large.");

        // The token's header names its type and algorithm and carries the certificate chain.
        JsonWebToken jwt;
        try
        {
            jwt = new JsonWebToken(token);
        }
        catch (Exception error) when (error is ArgumentException or SecurityTokenException)
        {
            throw Rejected("The workload token is malformed.");
        }

        if (jwt.Typ != WorkloadTokens.Type || jwt.Alg is not (SecurityAlgorithms.EcdsaSha256 or SecurityAlgorithms.RsaSha256))
            throw Rejected("The workload token has another type or algorithm.");

        var chain = Chain(jwt) ?? throw Rejected("The workload token's certificate chain is missing or too large.");
        var now = time.GetUtcNow();
        var trust = credentials.Trust;
        X509Certificate2[] certificates;
        try
        {
            certificates = [.. chain.Select(text => X509CertificateLoader.LoadCertificate(Convert.FromBase64String(text)))];
        }
        catch (Exception error) when (error is FormatException or CryptographicException)
        {
            throw Rejected("The workload token's certificates are malformed.");
        }

        // The leaf chains to a trusted authority and names a declared profile; it signed the token.
        var leaf = certificates[0];
        if (!WorkloadCertificates.Chains(trust.Authorities, leaf, certificates.Skip(1), WorkloadCertificates.ClientAuthentication, now))
            throw Rejected("The workload certificate is not trusted.");
        var profile = WorkloadCertificates.Profile(leaf, credentials.TrustDomain, out var problem)
            ?? throw Rejected($"The workload certificate {problem}.");
        if (!profiles.TryGetValue(profile, out var roles))
            throw Rejected($"The workload certificate names undeclared profile {profile}.");
        if (WorkloadTokens.Algorithm(leaf) != jwt.Alg)
            throw Rejected("The workload token's algorithm does not match its certificate.");

        using (var ec = leaf.GetECDsaPublicKey())
        using (var rsa = leaf.GetRSAPublicKey())
        {
            SecurityKey key = ec is not null ? new ECDsaSecurityKey(ec) : new RsaSecurityKey(rsa!);
            key.CryptoProviderFactory = WorkloadTokens.Providers;
            var result = await Handler.ValidateTokenAsync(jwt, new TokenValidationParameters
            {
                IssuerSigningKey = key,
                ValidAlgorithms = [jwt.Alg],
                ValidTypes = [WorkloadTokens.Type],
                RequireSignedTokens = true,
                ValidateIssuer = false,
                ValidateAudience = false,
                ValidateLifetime = false,
                RequireExpirationTime = false,
                ValidateIssuerSigningKey = false
            });
            if (!result.IsValid)
                throw Rejected("The workload token's signature is not valid.");
        }

        // The claims: the subject is the certificate's identity, and the lifetime is bounded and within the certificate's.
        if (Claim(jwt, JwtRegisteredClaimNames.Sub) != SpiffeIds.Profile(credentials.TrustDomain, profile))
            throw Rejected("The workload token's subject is not its certificate's identity.");

        var validated = new ValidatedWorkloadToken
        {
            Profile = profile,
            Role = default,
            Audience = Audience(jwt),
            Certificate = leaf,
            Intermediates = certificates[1..],
            CertificateSha256 = leaf.GetCertHashString(HashAlgorithmName.SHA256),
            Expires = Time(jwt, JwtRegisteredClaimNames.Exp)
        };
        Check(validated, owner, now);
        var issued = Time(jwt, JwtRegisteredClaimNames.Iat);
        if (issued > now + lifetime.ClockSkew)
            throw Rejected("The workload token is issued in the future.");
        if (validated.Expires - issued > WorkloadTokens.Lifetime || validated.Expires > validated.NotAfter)
            throw Rejected("The workload token's lifetime is too long.");

        return validated with { Role = Role(jwt, roles) };
    }

    /// <summary>The checks of every call, also on a cached token: the audience is the invoked owner, and the token and its leaf are current.</summary>
    public void Check(ValidatedWorkloadToken token, PlatformRole owner, DateTimeOffset now)
    {
        if (token.Audience != SpiffeIds.Owner(credentials.TrustDomain, owner))
            throw Rejected("The workload token is for another owner.");
        if (now >= token.Expires + lifetime.ClockSkew)
            throw Rejected("The workload token expired.");
        if (now > token.NotAfter)
            throw Rejected("The workload certificate expired.");
    }

    private static string[]? Chain(JsonWebToken jwt)
    {
        if (!jwt.TryGetHeaderValue<JsonElement>("x5c", out var x5c) || x5c.ValueKind != JsonValueKind.Array)
            return null;
        var length = x5c.GetArrayLength();
        if (length is 0 or > MaximumChain) return null;
        var chain = new string[length];
        var index = 0;
        foreach (var item in x5c.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= MaximumCertificateText } text)
                return null;
            chain[index++] = text;
        }

        return chain;
    }

    private PlatformRole Role(JsonWebToken jwt, IReadOnlyList<PlatformRole> roles) =>
        PlatformRoles.Parse(Claim(jwt, WorkloadTokens.RoleClaim) ?? "") is { } role && roles.Contains(role) && Workloads.Caller(role) is not null ? role
            : throw Rejected("The workload token's role is not a sending role of its profile.");

    internal static string Audience(JsonWebToken jwt) => jwt.Audiences.ToArray() is [var audience] ? audience : "";

    private static string? Claim(JsonWebToken jwt, string name) => jwt.TryGetPayloadValue<string>(name, out var value) ? value : null;

    private static readonly long LatestTime = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    private static DateTimeOffset Time(JsonWebToken jwt, string name) => jwt.TryGetPayloadValue<long>(name, out var seconds)
        && seconds > 0 && seconds < LatestTime ? DateTimeOffset.FromUnixTimeSeconds(seconds) : throw Rejected($"The workload token lacks {name}.");

    internal static OperationFailure Rejected(string message) => new(FailureCode.Unauthenticated, message);
}

/// <summary>
/// The workload tokens a receiver admitted, keyed by the token's SHA-256 with the trust generation they were validated under, each until
/// the earlier of its expiry and its certificate's. At most <see cref="Capacity"/> entries: when full, a new token is validated without
/// being cached. An entry of an older trust generation is validated again.
/// </summary>
public sealed class WorkloadTokenCache(int capacity = WorkloadTokenCache.Capacity)
{
    public const int Capacity = 10_000;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private sealed record Entry
    {
        public required ValidatedWorkloadToken Token { get; init; }
        public required long Generation { get; init; }
        public required DateTimeOffset Until { get; init; }
    }

    public int Count => _entries.Count;

    public static string Key(string token) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    public ValidatedWorkloadToken? Find(string key, long generation, DateTimeOffset now)
    {
        if (!_entries.TryGetValue(key, out var entry)) return null;
        if (entry.Generation == generation && now < entry.Until) return entry.Token;
        _entries.TryRemove(KeyValuePair.Create(key, entry));
        return null;
    }

    public void Add(string key, ValidatedWorkloadToken token, long generation, DateTimeOffset now)
    {
        var until = token.Expires < token.NotAfter ? token.Expires : token.NotAfter;
        if (until <= now) return;
        if (_entries.Count >= capacity)
            foreach (var expired in _entries.Where(entry => entry.Value.Until <= now || entry.Value.Generation != generation))
                _entries.TryRemove(expired);
        if (_entries.Count < capacity)
            _entries[key] = new() { Token = token, Generation = generation, Until = until };
    }
}
