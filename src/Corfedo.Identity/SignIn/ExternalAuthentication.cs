using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;

namespace Corfedo.Identity.SignIn;

/// <summary>Identity facts supplied only by the token-validated OIDC middleware, never a channel request body.</summary>
public sealed record ExternalAuthentication
{
    public required Guid ConnectionId { get; init; }
    public required long ConnectionRevision { get; init; }
    /// <summary>The workspace of the host that completed the sign-in.</summary>
    public required Guid TenantId { get; init; }
    public required string Issuer { get; init; }
    public required string Subject { get; init; }
    public string? DisplayName { get; init; }
    public string? Email { get; init; }
    public DateTimeOffset? AuthenticatedAt { get; init; }
    public string? AuthenticationContextClass { get; init; }
    public IReadOnlyList<string> AuthenticationMethods { get; init; } = [];
    /// <summary>The claims the connection's admission conditions name, recorded on the session for workspace admission.</summary>
    public IReadOnlyList<SessionAdmissionClaim> AdmissionClaims { get; init; } = [];
    /// <summary>The groups-claim values of the token when the connection has a groups claim; the session keeps those a claims group lists.</summary>
    public IReadOnlyList<string>? GroupClaimValues { get; init; }

    public void Validate()
    {
        if (ConnectionId == Guid.Empty || ConnectionRevision < 1 || TenantId == Guid.Empty || string.IsNullOrWhiteSpace(Issuer)
            || string.IsNullOrWhiteSpace(Subject) || Encoding.UTF8.GetByteCount(Issuer) > 512 || Encoding.UTF8.GetByteCount(Subject) > 512
            || DisplayName?.Length > 200 || Email?.Length > 320 || AuthenticationContextClass?.Length > 200
            || AuthenticationMethods.Count > 16 || AuthenticationMethods.Any(x => string.IsNullOrEmpty(x) || x.Length > 64)
            || AdmissionClaims.Count > 16 || AdmissionClaims.Sum(x => x.Values.Length) > 16
            || AdmissionClaims.Any(x => x.Count < 0 || x.Values.Any(value => Encoding.UTF8.GetByteCount(value) > 1024))
            || GroupClaimValues is { } groups && (groups.Count > Contracts.Access.SignInRules.MaximumGroupValues
                || groups.Any(x => x.Length == 0 || Encoding.UTF8.GetByteCount(x) > Contracts.Access.SignInRules.MaximumGroupValueBytes)))
            throw new OperationFailure(FailureCode.Unauthenticated, "Validated external identity is incomplete.");
    }
}
