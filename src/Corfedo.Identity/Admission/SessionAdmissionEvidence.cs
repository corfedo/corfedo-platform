using Corfedo.Data.Entities.Identity;

namespace Corfedo.Identity.Admission;

/// <summary>The admission input of the invoking browser session, read from its session row; null for any other invocation.</summary>
public interface ISessionAdmissionEvidence
{
    Task<SessionAdmissionEvidence?> GetAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Records the membership's credential revision on a session that records none, after admission left the caller an active member, and
    /// announces the session's change. A session that already records a revision is left as it is. The caller saves in its transaction.
    /// </summary>
    Task RecordCredentialRevisionAsync(SessionAdmissionEvidence session, TenantMembership member, CancellationToken cancellationToken);
}

public sealed record SessionAdmissionEvidence
{
    public required Guid SessionId { get; init; }
    public required Guid ConnectionId { get; init; }
    public required long IdentityRevision { get; init; }
    /// <summary>The membership credential revision the session records; null when it was created without a membership in the workspace.</summary>
    public required long? CredentialRevision { get; init; }
    public required IReadOnlyList<SessionAdmissionClaim> Claims { get; init; }
    /// <summary>The groups-claim values a claims group of the connection lists; null when the connection had no groups claim.</summary>
    public IReadOnlyList<string>? GroupClaimValues { get; init; }
}
