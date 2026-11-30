namespace Corfedo.Data.Entities.Integrations;

/// <summary>
/// Links one external user of one installation, by the provider's stable user ID, to one actor. One external user links to at most one
/// actor per installation and an actor links at most one account per installation. A link never authenticates a browser session.
/// </summary>
public sealed class IntegrationAccountLink
{
    public Guid LinkId { get; set; }
    public Guid TenantId { get; set; }
    public Guid InstallationId { get; set; }
    public string ExternalUserId { get; set; } = "";
    public string ExternalDisplayName { get; set; } = "";
    public Guid ActorId { get; set; }
    /// <summary>
    /// The member's credential revision (<see cref="Identity.TenantMembership.CredentialRevision"/>) when the account was linked. A removal of
    /// the member advances it, so the removal removes exactly the links made before it.
    /// </summary>
    public long CredentialRevision { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// A pending link request for an unlinked external user of an installation, with the name the provider shows for them and the prompt that
/// offers it (its channel and message). It grants nothing by itself; it is single-use and expires after <see cref="Lifetime"/>.
/// </summary>
public sealed class IntegrationLinkRequest
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public Guid RequestId { get; set; }
    public Guid TenantId { get; set; }
    public Guid InstallationId { get; set; }
    public string ExternalUserId { get; set; } = "";
    public string ExternalDisplayName { get; set; } = "";
    public string PromptChannelId { get; set; } = "";
    public string PromptMessageId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}

/// <summary>
/// One provider sign-in started by confirming a link request. Its ID is the OAuth state; it is bound to the request and to the session and
/// actor that confirmed it, carries the PKCE verifier, is single-use and expires with its request.
/// </summary>
public sealed class IntegrationLinkAttempt
{
    public Guid AttemptId { get; set; }
    public Guid TenantId { get; set; }
    public Guid RequestId { get; set; }
    public Guid SessionId { get; set; }
    public Guid ActorId { get; set; }
    public string CodeVerifier { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}
