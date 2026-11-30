using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Integrations;

/// <summary>Pending until the request is used or expires.</summary>
public enum IntegrationLinkRequestStatus { Pending = 0, Expired = 1 }

/// <summary>Started: the provider sign-in can begin at the returned address.</summary>
public enum IntegrationLinkConfirmOutcome { Started = 0, Expired = 1, AlreadyLinked = 2, ProviderUnavailable = 3 }

/// <summary>
/// Expired: the request or attempt expired, was used or no longer exists. OtherSession: the attempt was started in another session or by
/// another actor, and stays usable there. IdentityMismatch: the provider confirmed another external account or workspace. NotMember: the
/// caller is no longer an active member of the installation's tenant. AlreadyLinked: the external account or the caller is already linked
/// in the installation.
/// </summary>
public enum IntegrationLinkOutcome
{
    Linked = 0,
    Expired = 1,
    OtherSession = 2,
    IdentityMismatch = 3,
    NotMember = 4,
    AlreadyLinked = 5,
    ProviderUnavailable = 6
}

internal static class LinkRules
{
    // Entra's authorization codes are over 1,000 characters long.
    public const int MaximumCodeLength = 4096;

    public static void Required(Guid id, string name)
    {
        if (id == Guid.Empty) throw new OperationFailure(FailureCode.InvalidArgument, $"{name} is required.");
    }
}

/// <summary>A pending link request as the person opening its link sees it: the external workspace and account it would link.</summary>
[Operation("integrations.link_requests.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record GetIntegrationLinkRequestRequest : IOperation<GetIntegrationLinkRequestResponse>
{
    [Key(0)] public required Guid RequestId { get; init; }
    public void Validate() => LinkRules.Required(RequestId, "A link request");
}

[MessagePackObject]
public sealed record GetIntegrationLinkRequestResponse
{
    [Key(0)] public required Guid RequestId { get; init; }
    [Key(1)] public required IntegrationProviderKind Provider { get; init; }
    [Key(2)] public required string ExternalWorkspaceName { get; init; }
    [Key(3)] public required string ExternalDisplayName { get; init; }
    [Key(4)] public required IntegrationLinkRequestStatus Status { get; init; }
    [Key(5)] public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>
/// Confirms a link request as the caller: starts one provider sign-in attempt bound to the request, the caller's session and the caller,
/// with a server-held PKCE verifier. The attempt ID is the OAuth state; it is single-use and expires with the request.
/// </summary>
[Operation("integrations.link_requests.confirm", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record ConfirmIntegrationLinkRequestRequest : IOperation<ConfirmIntegrationLinkRequestResponse>
{
    [Key(0)] public required Guid RequestId { get; init; }
    public void Validate() => LinkRules.Required(RequestId, "A link request");
}

[MessagePackObject]
public sealed record ConfirmIntegrationLinkRequestResponse
{
    [Key(0)] public required IntegrationLinkConfirmOutcome Outcome { get; init; }
    /// <summary>The provider's authorization address when the attempt started.</summary>
    [Key(1)] public string? AuthorizationUrl { get; init; }
}

/// <summary>
/// Completes a link attempt with the provider's authorization code. Only the session and actor that started the attempt can complete it,
/// and the link is created only when the provider confirms the request's external account in the installation's workspace.
/// </summary>
[Operation("integrations.link_attempts.complete", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record CompleteIntegrationLinkAttemptRequest : IOperation<CompleteIntegrationLinkAttemptResponse>
{
    [Key(0)] public required Guid AttemptId { get; init; }
    [Key(1)] public required string Code { get; init; }

    public void Validate()
    {
        LinkRules.Required(AttemptId, "A link attempt");
        if (string.IsNullOrEmpty(Code) || Code.Length > LinkRules.MaximumCodeLength || Code.Any(char.IsControl))
            throw new OperationFailure(FailureCode.InvalidArgument, "An authorization code is required.");
    }
}

[MessagePackObject]
public sealed record CompleteIntegrationLinkAttemptResponse
{
    [Key(0)] public required IntegrationLinkOutcome Outcome { get; init; }
    /// <summary>The created link when the outcome is <see cref="IntegrationLinkOutcome.Linked"/>.</summary>
    [Key(1)] public IntegrationAccountLinkSummary? Link { get; init; }
    /// <summary>The provider of the attempt's installation; null when the attempt or its request no longer exists.</summary>
    [Key(2)] public IntegrationProviderKind? Provider { get; init; }
}

[MessagePackObject]
public sealed record IntegrationAccountLinkSummary
{
    [Key(0)] public required Guid LinkId { get; init; }
    [Key(1)] public required Guid InstallationId { get; init; }
    [Key(2)] public required IntegrationProviderKind Provider { get; init; }
    [Key(3)] public required string ExternalWorkspaceName { get; init; }
    [Key(4)] public required string ExternalDisplayName { get; init; }
    [Key(5)] public required DateTimeOffset LinkedAt { get; init; }
}

/// <summary>The caller's external account links in the tenant, most recent first.</summary>
[Operation("integrations.links.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record ListIntegrationAccountLinksRequest : IOperation<ListIntegrationAccountLinksResponse>;

[MessagePackObject]
public sealed record ListIntegrationAccountLinksResponse
{
    [Key(0)] public required IReadOnlyList<IntegrationAccountLinkSummary> Links { get; init; }
}

/// <summary>Removes one of the caller's links; later requests from that external account get the link prompt again.</summary>
[Operation("integrations.links.remove", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record RemoveIntegrationAccountLinkRequest : IOperation<RemoveIntegrationAccountLinkResponse>
{
    [Key(0)] public required Guid LinkId { get; init; }
    public void Validate() => LinkRules.Required(LinkId, "A link");
}

[MessagePackObject]
public sealed record RemoveIntegrationAccountLinkResponse
{
    [Key(0)] public required Guid LinkId { get; init; }
}

/// <summary>An installation's linked accounts for its administrators, most recently linked first.</summary>
[Operation("integrations.installation_links.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsRead)]
[MessagePackObject]
public sealed record ListInstallationAccountLinksRequest : IOperation<ListInstallationAccountLinksResponse>
{
    public const int MaximumLimit = 100, MaximumCursorLength = 512;

    [Key(0)] public required Guid InstallationId { get; init; }
    [Key(1)] public string? Cursor { get; init; }
    [Key(2)] public int Limit { get; init; } = 50;

    public void Validate()
    {
        LinkRules.Required(InstallationId, "An installation");
        if (Limit is < 1 or > MaximumLimit || Cursor is { Length: 0 or > MaximumCursorLength })
            throw new OperationFailure(FailureCode.InvalidArgument, $"A page has 1–{MaximumLimit} links and an optional cursor.");
    }
}

[MessagePackObject]
public sealed record ListInstallationAccountLinksResponse
{
    [Key(0)] public required IReadOnlyList<InstallationAccountLink> Links { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
}

[MessagePackObject]
public sealed record InstallationAccountLink
{
    [Key(0)] public required Guid LinkId { get; init; }
    [Key(1)] public required string ExternalDisplayName { get; init; }
    [Key(2)] public required Guid ActorId { get; init; }
    /// <summary>The linked member's name in the workspace; null when they have none.</summary>
    [Key(3)] public string? ActorName { get; init; }
    [Key(4)] public required DateTimeOffset LinkedAt { get; init; }
}

/// <summary>
/// Removes a linked account of an installation; later requests from that external account get the link prompt again. Runs already started
/// for it continue.
/// </summary>
[Operation("integrations.installation_links.remove", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite)]
[MessagePackObject]
public sealed record RemoveInstallationAccountLinkRequest : IOperation<RemoveInstallationAccountLinkResponse>
{
    [Key(0)] public required Guid InstallationId { get; init; }
    [Key(1)] public required Guid LinkId { get; init; }

    public void Validate()
    {
        LinkRules.Required(InstallationId, "An installation");
        LinkRules.Required(LinkId, "A link");
    }
}

[MessagePackObject]
public sealed record RemoveInstallationAccountLinkResponse
{
    [Key(0)] public required Guid LinkId { get; init; }
}
