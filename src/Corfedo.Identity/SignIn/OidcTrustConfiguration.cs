using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Access;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Identity.Admission;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Corfedo.Identity.SignIn;

/// <summary>One configuration revision of a sign-in connection, with its decrypted client secret.</summary>
public sealed record OidcTrustConfiguration
{
    public required Guid ConnectionId { get; init; }
    public required long Revision { get; init; }
    public required string Name { get; init; }
    public required string Issuer { get; init; }
    public required string ClientId { get; init; }
    public required string ClientSecret { get; init; }
    public required IReadOnlyList<string> Scopes { get; init; }
    public SignInSubjectMapping SubjectMapping { get; init; }
    public string? EmailClaim { get; init; } = "email";
    public string? DisplayNameClaim { get; init; } = "name";
    public IReadOnlyList<SignInAdmissionCondition> AdmissionConditions { get; init; } = [];
    public string? GroupsClaim { get; init; }
    public SignInGroupsAbsence? GroupsClaimAbsent { get; init; }
    public override string ToString() => $"OIDC connection {ConnectionId:D} revision {Revision}";

    public void Validate()
    {
        if (ConnectionId == Guid.Empty || Revision < 1 || string.IsNullOrWhiteSpace(ClientId) || string.IsNullOrWhiteSpace(ClientSecret)
            || !Uri.TryCreate(Issuer, UriKind.Absolute, out var issuer) || issuer.Scheme is not ("https" or "http")
            || issuer.Query.Length != 0 || issuer.Fragment.Length != 0 || issuer.UserInfo.Length != 0
            || !Scopes.Contains("openid", StringComparer.Ordinal) || Scopes.Count > 32
            || Scopes.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 128 || x.Any(char.IsWhiteSpace)) || !Enum.IsDefined(SubjectMapping))
            throw new InvalidOperationException("Stored OIDC trust requires an issuer URL, confidential client and bounded scopes including openid.");
    }

    /// <summary>The claims the admission conditions name, as a validated ID token carries them; sessions record them for admission.</summary>
    public List<SessionAdmissionClaim> AdmissionClaims(ClaimsPrincipal principal) =>
        AdmissionEvaluation.Record(AdmissionConditions, claim => principal.FindAll(claim).Select(x => x.Value).ToArray());

    /// <summary>Whether a validated ID token satisfies every admission condition.</summary>
    public bool Admits(ClaimsPrincipal principal) => AdmissionEvaluation.Admits(AdmissionConditions, AdmissionClaims(principal));

    /// <summary>
    /// The groups-claim values of a validated ID token, distinct, or why they cannot be read; null when the revision has no groups claim. The
    /// payload is read rather than the principal, which has no claim for an empty list. A provider that leaves groups out for too many (Entra
    /// names the claim in <c>_claim_names</c>, or sets <c>hasgroups</c>) is an overage, never an empty list. The claim is a string or a list
    /// of strings.
    /// </summary>
    public SignInGroupClaim? GroupClaim(JsonWebToken token)
    {
        if (GroupsClaim is not { } name) return null;
        if (token.TryGetPayloadValue<bool>("hasgroups", out var hasGroups) && hasGroups
            || token.TryGetPayloadValue<object>("_claim_names", out var names) && names is JsonElement { ValueKind: JsonValueKind.Object } named
                && named.TryGetProperty(name, out _))
            return new() { Error = AccessGroupsError.Overage };
        if (!token.TryGetPayloadValue<object>(name, out var claim) || claim is null or JsonElement { ValueKind: JsonValueKind.Null })
            return GroupsClaimAbsent == SignInGroupsAbsence.NoGroups ? new() { Values = [] } : new() { Error = AccessGroupsError.Missing };
        string?[] read = claim switch
        {
            string value => [value],
            JsonElement { ValueKind: JsonValueKind.Array } list when list.GetArrayLength() <= SignInRules.MaximumGroupValues
                => [.. list.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : null)],
            _ => [null]
        };
        if (read.Any(x => string.IsNullOrEmpty(x) || Encoding.UTF8.GetByteCount(x) > SignInRules.MaximumGroupValueBytes))
            return new() { Error = AccessGroupsError.Malformed };
        return new() { Values = read.Distinct(StringComparer.Ordinal).ToArray()! };
    }

    /// <summary>
    /// The subject value of a validated ID token under the connection's mapping: the single <c>sub</c>, or for Entra ID the single
    /// <c>tid</c> and <c>oid</c> GUIDs as <c>{tid}/{oid}</c>. Null when the token does not carry exactly those claims.
    /// </summary>
    public string? Subject(ClaimsPrincipal principal)
    {
        static string? Single(ClaimsPrincipal principal, string type) => principal.FindAll(type).ToArray() is [var claim] ? claim.Value : null;
        return SubjectMapping switch
        {
            SignInSubjectMapping.Subject => Single(principal, "sub"),
            SignInSubjectMapping.EntraObjectId => Guid.TryParseExact(Single(principal, "tid"), "D", out var tenant)
                && Guid.TryParseExact(Single(principal, "oid"), "D", out var objectId) ? $"{tenant:D}/{objectId:D}" : null,
            _ => null
        };
    }

    internal static async Task<OidcTrustConfiguration> ReadAsync(CorfedoDbContext db, SecretEncryption encryption, string name, SignInConnectionRevision revision,
        CancellationToken cancellationToken)
    {
        byte[] plaintext;
        if (revision.SecretId is { } secretId)
        {
            var secret = await db.AcrossTenants(db.SignInSecrets).AsNoTracking()
                .SingleAsync(x => x.SecretId == secretId && x.TenantId == revision.TenantId, cancellationToken);
            plaintext = Decrypt(encryption, secret.SecretId, secret.TenantId, secret.Purpose, secret.KeyId, secret.Nonce, secret.Ciphertext, secret.Tag);
        }
        else
        {
            var secret = await db.InstallationSecrets.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).AsNoTracking()
                .SingleAsync(x => x.SecretId == revision.InstallationSecretId, cancellationToken);
            plaintext = Decrypt(encryption, secret.SecretId, null, secret.Purpose, secret.KeyId, secret.Nonce, secret.Ciphertext, secret.Tag);
        }
        try
        {
            var configuration = new OidcTrustConfiguration
            {
                ConnectionId = revision.ConnectionId, Revision = revision.Revision, Name = name, Issuer = revision.Issuer, ClientId = revision.ClientId,
                ClientSecret = new UTF8Encoding(false, true).GetString(plaintext), Scopes = Array.AsReadOnly(revision.Scopes.ToArray()),
                SubjectMapping = revision.SubjectMapping, EmailClaim = revision.EmailClaim, DisplayNameClaim = revision.DisplayNameClaim,
                GroupsClaim = revision.GroupsClaim, GroupsClaimAbsent = revision.GroupsClaimAbsent,
                AdmissionConditions = Array.AsReadOnly(revision.AdmissionConditions
                    .Select(x => new SignInAdmissionCondition { Claim = x.Claim, Kind = x.Kind, Value = x.Value })
                    .ToArray())
            };
            configuration.Validate();
            return configuration;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static byte[] Decrypt(SecretEncryption encryption, Guid id, Guid? tenant, string purpose, string keyId, byte[] nonce, byte[] ciphertext, byte[] tag)
    {
        if (purpose != SecretStorage.SignInPurpose) throw new InvalidOperationException("OIDC trust references a secret with another purpose.");
        return encryption.Decrypt(id, tenant, purpose, new() { KeyId = keyId, Nonce = nonce, Ciphertext = ciphertext, Tag = tag });
    }
}

/// <summary>The groups claim of an ID token: its distinct values, or why they cannot be read.</summary>
public sealed record SignInGroupClaim
{
    public IReadOnlyList<string>? Values { get; init; }
    public AccessGroupsError? Error { get; init; }
}
