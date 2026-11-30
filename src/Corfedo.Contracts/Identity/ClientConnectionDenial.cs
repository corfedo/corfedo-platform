namespace Corfedo.Contracts.Identity;

/// <summary>Why a client connection no longer grants access; None when it is current.</summary>
public enum ClientConnectionDenial
{
    None, Unknown, Revoked, Expired, AuthenticationTooOld, Inactive, ActorUnavailable, MembershipUnavailable, TenantUnavailable,
    ClientNotAllowed, PolicyUnsatisfied, UpstreamUnavailable, ApiKeysDisabled, GroupNotAllowed
}
