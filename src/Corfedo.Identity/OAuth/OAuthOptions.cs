using Corfedo.Identity.OAuth.Validation;
using Corfedo.Contracts.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Identity.OAuth;

/// <summary>
/// Token, interaction and transaction lifetimes and the client limits (<c>Identity:OAuth</c>). Issuers and resources are per workspace host:
/// each workspace origin is the issuer (and client-assertion audience) of its own tokens, with the API and MCP resources below it (see Hosting).
/// </summary>
public sealed class OAuthSettings : ISettings
{
    public static string Section => "Identity:OAuth";

    /// <summary>Clients refresh ahead of expiry (VS Code within five minutes), so shorter access tokens make them refresh continuously.</summary>
    public static readonly TimeSpan MinimumAccessTokenLifetime = TimeSpan.FromMinutes(10);
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(10);
    public TimeSpan AuthorizationCodeLifetime { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan InteractionLifetime { get; set; } = TimeSpan.FromMinutes(10);
    public ClientConnectionLimits Human { get; set; } = new();
    public ClientAssertionLimits Assertions { get; set; } = new();
    public DpopLimits Dpop { get; set; } = new();
    // Bounds the security-decision commit, independent of client disconnects.
    public TimeSpan CommitTimeout { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public void Validate()
    {
        if (AccessTokenLifetime < MinimumAccessTokenLifetime || AccessTokenLifetime > TimeSpan.FromHours(1) || AuthorizationCodeLifetime <= TimeSpan.Zero
            || AuthorizationCodeLifetime > TimeSpan.FromMinutes(10) || InteractionLifetime <= TimeSpan.Zero || InteractionLifetime > TimeSpan.FromHours(1)
            || CommitTimeout <= TimeSpan.Zero || CommitTimeout > TimeSpan.FromMinutes(1) || LockTimeout <= TimeSpan.Zero || LockTimeout > TimeSpan.FromMinutes(1))
            throw new InvalidOperationException("OAuth lifetimes must be positive and within their supported bounds.");
        Human.Validate();
        Assertions.Validate();
        Dpop.Validate();
    }
}

/// <summary>
/// The OAuth key material of this process, loaded from the operator's JWK Set files (<see cref="Keys.OAuthKeys"/>): the issuer's signing and
/// encryption keys, or only the public verification keys in a validation-only process.
/// </summary>
public sealed class OAuthOptions
{
    // Signing and encryption private keys; the issuer role only. Validation-only roles use VerificationKeys.
    public IReadOnlyList<SecurityKey> SigningKeys { get; set; } = [];
    public IReadOnlyList<SecurityKey> EncryptionKeys { get; set; } = [];
    public IReadOnlyList<SecurityKey> VerificationKeys { get; set; } = [];

    public void ValidateIssuer()
    {
        ValidateKeys(SigningKeys, "signing", requirePrivate: true);
        ValidateKeys(EncryptionKeys, "encryption", requirePrivate: true);
    }

    public void ValidateValidationOnly() => ValidateKeys(VerificationKeys, "verification", requirePrivate: false);

    private static bool HasPrivateMaterial(SecurityKey key) => key switch
    {
        JsonWebKey jwk => jwk.HasPrivateKey,
        ECDsaSecurityKey ec => ExportsPrivate(() => ec.ECDsa.ExportParameters(true)),
        RsaSecurityKey rsa => rsa.PrivateKeyStatus == PrivateKeyStatus.Exists,
        AsymmetricSecurityKey asymmetric => asymmetric.PrivateKeyStatus == PrivateKeyStatus.Exists,
        SymmetricSecurityKey => true,
        _ => false
    };

    // The framework reports Unknown for some imported elliptic-curve keys; exporting the private parameters is authoritative.
    private static bool ExportsPrivate(Action export)
    {
        try
        {
            export();
            return true;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    private static void ValidateKeys(IReadOnlyList<SecurityKey> keys, string purpose, bool requirePrivate)
    {
        if (keys.Count == 0) throw new InvalidOperationException($"At least one OAuth {purpose} key is required.");
        var ids = keys.Select(x => x.KeyId).ToArray();
        if (ids.Any(string.IsNullOrEmpty) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new InvalidOperationException($"OAuth {purpose} keys require unique key identifiers.");
        if (!requirePrivate && keys.Any(HasPrivateMaterial))
            throw new InvalidOperationException($"OAuth {purpose} configuration must contain public material only.");
        if (requirePrivate && keys.Any(x => !HasPrivateMaterial(x)))
            throw new InvalidOperationException($"OAuth {purpose} keys must contain private material.");
    }
}

/// <summary>Accepted private_key_jwt client assertion bounds. PostgreSQL arbitrates replay and cleanup eligibility.</summary>
public sealed record ClientAssertionLimits
{
    public int MaximumJtiLength { get; init; } = 128;
    public TimeSpan MaximumLifetime { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan MaximumFutureIssue { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan MaximumPastIssue { get; init; } = TimeSpan.FromSeconds(90);

    public void Validate()
    {
        if (MaximumJtiLength is < 1 or > 128 || MaximumLifetime <= TimeSpan.Zero || MaximumLifetime > TimeSpan.FromMinutes(5)
            || MaximumFutureIssue < TimeSpan.Zero || MaximumPastIssue <= TimeSpan.Zero)
            throw new InvalidOperationException("Client assertion limits are out of range.");
    }
}

/// <summary>Bounded pruning of expired OAuth records by the issuer (<c>Identity:OAuth:Maintenance</c>).</summary>
public sealed record OAuthMaintenanceOptions : ISettings
{
    public static string Section => "Identity:OAuth:Maintenance";

    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(5);
    public int BatchSize { get; init; } = 500;
    public int MaximumBatchesPerRun { get; init; } = 20;
    public TimeSpan RunBudget { get; init; } = TimeSpan.FromSeconds(30);
    // Margin added to the longest refresh lifetime before framework records become eligible for pruning.
    public TimeSpan RetentionMargin { get; init; } = TimeSpan.FromDays(1);
    // Longest refresh lifetime ever configured. Credentials issued under earlier, longer limits stay protected.
    public TimeSpan LongestIssuedRefreshLifetime { get; init; } = TimeSpan.FromDays(30);

    public TimeSpan PruneAge(ClientConnectionLimits human) => (LongestIssuedRefreshLifetime > human.MaximumInactivity
        ? LongestIssuedRefreshLifetime : human.MaximumInactivity) + RetentionMargin;

    public void Validate()
    {
        if (Interval <= TimeSpan.Zero || BatchSize is < 1 or > 1000 || MaximumBatchesPerRun < 1 || RunBudget <= TimeSpan.Zero
            || RetentionMargin < TimeSpan.Zero)
            throw new InvalidOperationException("OAuth maintenance limits are out of range.");
    }

    /// <summary>
    /// Pruning a redeemed refresh token before its replay window closes would stop replay from revoking the family, so the retention basis
    /// covers every refresh lifetime the issuer can produce.
    /// </summary>
    public void ValidateRetention(OAuthSettings settings)
    {
        if (LongestIssuedRefreshLifetime < settings.Human.InactivityExpiry || LongestIssuedRefreshLifetime < settings.AccessTokenLifetime)
            throw new InvalidOperationException("The retention basis must cover every refresh lifetime the issuer can produce.");
    }
}

public sealed record DpopLimits
{
    public TimeSpan ProofMaximumAge { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan ProofMaximumFutureSkew { get; init; } = TimeSpan.FromSeconds(5);
    public int ResourceReplayCacheEntries { get; init; } = 100_000;

    public void Validate()
    {
        if (ProofMaximumAge < TimeSpan.FromSeconds(10) || ProofMaximumAge > TimeSpan.FromSeconds(300)
            || ProofMaximumFutureSkew < TimeSpan.Zero || ProofMaximumFutureSkew > TimeSpan.FromSeconds(60)
            || ResourceReplayCacheEntries is < 1000 or > 10_000_000)
            throw new InvalidOperationException("DPoP limits are outside their supported bounds.");
    }
}
