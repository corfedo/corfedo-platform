namespace Corfedo.Contracts.Authorization;

/// <summary>
/// The access episode in which work done for a member was admitted: the membership's credential revision, which advances at every
/// restriction, lift, removal and restoration of the member's access, and the actor's security revision. Work completed later takes
/// effect only while both are unchanged and the member still has effective access; permissions are checked when the effect happens.
/// </summary>
public sealed record AccessStamp
{
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public required long MemberRevision { get; init; }
    public required long SecurityRevision { get; init; }
}
