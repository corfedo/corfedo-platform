namespace Corfedo.Data.Entities.Integrations;

/// <summary>Which Entra tenants may use the app: its own (a tenant app) or every organisation (a deployment app).</summary>
public enum TeamsAppAudience { SingleOrganization = 0, MultipleOrganizations = 1 }

public enum TeamsCredentialKind { Secret = 0, Certificate = 1 }

/// <summary>
/// The Teams part of an <see cref="IntegrationApp"/>, 1:1 by app ID: the Entra application, its home tenant and its credential. A deployment
/// app has no tenant: role configuration holds its credential and the row holds its identity only. A tenant app holds its credential in a
/// tenant secret envelope: the client secret, or the certificate with its private key as PEM. The Entra application ID is unique across
/// the deployment once entered. The app package's version and the fingerprint of its content are stored together once a package was issued.
/// </summary>
public sealed class TeamsApp
{
    public Guid AppId { get; set; }
    /// <summary>The app's tenant, as on its <see cref="IntegrationApp"/>; the secret envelope belongs to it.</summary>
    public Guid? TenantId { get; set; }
    public TeamsAppAudience Audience { get; set; }
    /// <summary>The Entra application (client) ID, which is also the bot's ID.</summary>
    public Guid? ApplicationId { get; set; }
    /// <summary>The Entra tenant the application is registered in, whose token endpoint issues the app's tokens.</summary>
    public Guid? HomeTenantId { get; set; }
    public TeamsCredentialKind? CredentialKind { get; set; }
    public Guid? CredentialSecretId { get; set; }
    /// <summary>The major version of the latest package issued, raised when the package's content changes.</summary>
    public int? PackageVersion { get; set; }
    /// <summary>The SHA-256 of the latest package's content without its version.</summary>
    public byte[]? PackageFingerprint { get; set; }
}

/// <summary>How the Microsoft administrator answered a binding's admin consent request.</summary>
public enum TeamsConsentOutcome { Granted = 0, Declined = 1 }

/// <summary>How a forwarded binding ended before its expiry.</summary>
public enum TeamsBindingEnd { Confirmed = 0, Rejected = 1, Cancelled = 2 }

/// <summary>
/// The Teams part of an <see cref="IntegrationPendingInstall"/> that binds an Entra tenant through admin consent, 1:1 by pending ID: the name
/// the administrator gives the Microsoft tenant and, for a binding forwarded to a Microsoft administrator, the consent recorded by the
/// forwarded callback and how the request ended. A direct binding lives <see cref="IntegrationPendingInstall.Lifetime"/>, a forwarded one
/// <see cref="ForwardedLifetime"/>.
/// </summary>
public sealed class TeamsPendingBinding
{
    public const int MaximumTenantNameLength = 64;
    public static readonly TimeSpan ForwardedLifetime = TimeSpan.FromDays(7);

    public Guid PendingId { get; set; }
    public Guid TenantId { get; set; }
    public string TenantName { get; set; } = "";
    public bool Forwarded { get; set; }
    public TeamsConsentOutcome? Consent { get; set; }
    /// <summary>The Entra tenant that granted consent, as the consent callback named it.</summary>
    public Guid? ConsentTenantId { get; set; }
    public DateTimeOffset? ConsentAt { get; set; }
    public TeamsBindingEnd? End { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
}
