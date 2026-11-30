namespace Corfedo.Data.Entities.Integrations;

/// <summary>Draft until its credentials are complete and checked, then Ready; Disabled by an administrator.</summary>
public enum IntegrationAppState { Draft = 0, Ready = 1, Disabled = 2 }

/// <summary>
/// An app of a provider that installations are installed through: what every provider's app has. A deployment app has no tenant and serves
/// every tenant; a tenant app belongs to one tenant. The provider's own fields are a record beside it with the same app ID, such as
/// <see cref="SlackApp"/>. Every change of its state or configuration advances <see cref="Revision"/>, which the change feed announces.
/// </summary>
public sealed class IntegrationApp
{
    public const int MaximumNameLength = 64;

    public Guid AppId { get; set; }
    public IntegrationProvider Provider { get; set; }
    public Guid? TenantId { get; set; }
    public string Name { get; set; } = "";
    public IntegrationAppState State { get; set; }
    public long Revision { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// The latest check of a tenant app's credential, such as a connection opened or a request verified with it. Runtime state beside the app's
/// configuration, written when the outcome changes; a check of a replaced credential no longer applies.
/// </summary>
public sealed class IntegrationAppCheck
{
    public const int MaximumFailureCodeLength = 64;

    public Guid AppId { get; set; }
    /// <summary>The secret ID of the checked credential.</summary>
    public Guid CredentialId { get; set; }
    public DateTimeOffset? SucceededAt { get; set; }
    public DateTimeOffset? FailedAt { get; set; }
    /// <summary>The provider's error code, or Corfedo's when the credential opened another app's connection.</summary>
    public string? FailureCode { get; set; }
}

/// <summary>
/// One install of an app started by an administrator. Its ID is the provider's OAuth state; it is bound to the tenant, the administrator, the
/// browser session and the app, is single-use and expires after <see cref="Lifetime"/>.
/// </summary>
public sealed class IntegrationPendingInstall
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public Guid PendingId { get; set; }
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public Guid SessionId { get; set; }
    public Guid AppId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    /// <summary>The profile and selection a new installation starts with; a reinstall keeps its own.</summary>
    public Guid? ProfileId { get; set; }
    public IntegrationResourceSelection Selection { get; set; } = new();
}
