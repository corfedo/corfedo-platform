namespace Corfedo.Contracts.Authorization;

/// <summary>
/// The access episode in which work done for a member was admitted: the membership's credential revision, which advances at every
/// restriction, lift, removal and restoration of the member's access and at a setup or recovery appointment, and the actor's security
/// revision, which advances at security changes of the account such as linking another identity. Work completed later takes effect only
/// while both are unchanged and the member still has effective access. The permissions the effect needs are not part of the episode;
/// the work that applies the effect checks them.
/// </summary>
public sealed record AccessStamp
{
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public required long MemberRevision { get; init; }
    public required long SecurityRevision { get; init; }
}
