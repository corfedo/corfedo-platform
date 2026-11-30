using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Integrations;

public enum TeamsAppKind { Deployment = 0, Tenant = 1 }

public enum TeamsAppStatus { Draft = 0, Ready = 1, Disabled = 2 }

public enum TeamsCredentialType { Secret = 0, Certificate = 1 }

internal static class TeamsAppRules
{
    // Teams shows at most 30 characters of an app's short name.
    public const int MaximumNameLength = 30, MaximumSecretLength = 256, MaximumCertificateBytes = 64 * 1024, MaximumPasswordLength = 256;

    public static void Name(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaximumNameLength || name.Trim() != name)
            throw new OperationFailure(FailureCode.InvalidArgument, $"An app has a name of 1–{MaximumNameLength} characters.");
    }
}

[MessagePackObject]
public sealed record TeamsAppSummary
{
    [Key(0)] public required Guid AppId { get; init; }
    [Key(1)] public required TeamsAppKind Kind { get; init; }
    [Key(2)] public required string Name { get; init; }
    /// <summary>The Entra application (client) ID, once entered.</summary>
    [Key(3)] public Guid? ApplicationId { get; init; }
    [Key(4)] public required TeamsAppStatus Status { get; init; }
    [Key(5)] public required long Revision { get; init; }
}

/// <summary>
/// A Teams app and its setup: its Entra identity, which write-only credential is set, the addresses to register with Microsoft and the latest
/// token request with its credential. Credentials are never returned.
/// </summary>
[MessagePackObject]
public sealed record TeamsAppDetail
{
    [Key(0)] public required TeamsAppSummary Summary { get; init; }
    /// <summary>The Entra tenant the application is registered in.</summary>
    [Key(1)] public Guid? HomeTenantId { get; init; }
    /// <summary>The kind of the stored credential; null while none is set. A deployment app's credential is configured, so it is null too.</summary>
    [Key(2)] public TeamsCredentialType? Credential { get; init; }
    /// <summary>Where the Bot Connector sends activities.</summary>
    [Key(3)] public required string MessagingEndpoint { get; init; }
    /// <summary>Where Microsoft returns an administrator after admin consent given in Corfedo.</summary>
    [Key(4)] public required string ConsentRedirectUrl { get; init; }
    /// <summary>Where Microsoft returns a Microsoft administrator after admin consent given through a forwarded link.</summary>
    [Key(5)] public required string ForwardedConsentRedirectUrl { get; init; }
    /// <summary>Where Microsoft returns a person linking their account.</summary>
    [Key(6)] public required string LinkRedirectUrl { get; init; }
    /// <summary>The latest token request with the app's current credential; absent before one.</summary>
    [Key(7)] public TeamsAppCheckView? Check { get; init; }
}

/// <summary>
/// A token request with the app's credential: the success and failure since the credential was set, each recorded when the outcome changed;
/// the later one is the current outcome. The failure code is Entra's error code (<c>AADSTS…</c>), or Corfedo's when Entra gave none.
/// </summary>
[MessagePackObject]
public sealed record TeamsAppCheckView
{
    [Key(0)] public DateTimeOffset? SucceededAt { get; init; }
    [Key(1)] public DateTimeOffset? FailedAt { get; init; }
    [Key(2)] public string? FailureCode { get; init; }
}

/// <summary>The deployment's Teams apps and the tenant's own apps.</summary>
[Operation("integrations.teams_apps.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsRead)]
[MessagePackObject]
public sealed record ListTeamsAppsRequest : IOperation<ListTeamsAppsResponse>
{
    public const int MaximumApps = 100;
}

[MessagePackObject]
public sealed record ListTeamsAppsResponse
{
    [Key(0)] public required IReadOnlyList<TeamsAppSummary> Apps { get; init; }
}

[Operation("integrations.teams_apps.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsRead)]
[MessagePackObject]
public sealed record GetTeamsAppRequest : IOperation<GetTeamsAppResponse>
{
    [Key(0)] public required Guid AppId { get; init; }
    public void Validate() => LinkRules.Required(AppId, "An app");
}

[MessagePackObject]
public sealed record GetTeamsAppResponse
{
    [Key(0)] public required TeamsAppDetail App { get; init; }
}

[MessagePackObject]
public sealed record CreateTeamsAppResponse
{
    [Key(0)] public required TeamsAppDetail App { get; init; }
}

[MessagePackObject]
public sealed record SetTeamsAppCredentialsResponse
{
    [Key(0)] public required TeamsAppDetail App { get; init; }
}

[MessagePackObject]
public sealed record SetTeamsAppEnabledResponse
{
    [Key(0)] public required TeamsAppDetail App { get; init; }
}

/// <summary>Creates a draft tenant app, whose page lists the addresses to register in Entra and the Bot Framework.</summary>
[Operation("integrations.teams_apps.create", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite)]
[MessagePackObject]
public sealed record CreateTeamsAppRequest : IOperation<CreateTeamsAppResponse>
{
    [Key(0)] public required string Name { get; init; }
    public void Validate() => TeamsAppRules.Name(Name);
}

/// <summary>
/// Sets a tenant app's Entra application ID, home tenant and credential, then requests an app token with it from the home tenant. The
/// credential is write-only: without a secret or certificate the stored one is kept. A certificate is PKCS#12 (with its password when it has
/// one) or PEM with its private key, and is stored as PEM. The app is Ready once the token is issued for the application; a refused
/// request leaves it a draft with the failure on its check.
/// </summary>
[Operation("integrations.teams_apps.set_credentials", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetTeamsAppCredentialsRequest : IOperation<SetTeamsAppCredentialsResponse>
{
    [Key(0)] public required Guid AppId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public required Guid ApplicationId { get; init; }
    [Key(3)] public required Guid HomeTenantId { get; init; }
    [Key(4)] public string? ClientSecret { get; init; }
    [Key(5)] public byte[]? Certificate { get; init; }
    [Key(6)] public string? CertificatePassword { get; init; }

    public void Validate()
    {
        InstallationRules.Revision(AppId, ExpectedRevision);
        if (ApplicationId == Guid.Empty || HomeTenantId == Guid.Empty || (ClientSecret is not null && Certificate is not null)
            || ClientSecret is { Length: 0 or > TeamsAppRules.MaximumSecretLength }
            || Certificate is { Length: 0 or > TeamsAppRules.MaximumCertificateBytes } || CertificatePassword is { Length: > TeamsAppRules.MaximumPasswordLength }
            || (CertificatePassword is not null && Certificate is null))
            throw new OperationFailure(FailureCode.InvalidArgument,
                "Enter the application ID and directory ID from the app's Overview page in Microsoft Entra, and a client secret or a certificate.");
    }

    public override string ToString() => nameof(SetTeamsAppCredentialsRequest);
}

/// <summary>
/// Disables a tenant app: its ingress and delivery stop and cancellation of its installations' nonterminal runs is requested. Enabling
/// returns it to Ready when its latest token request succeeded, otherwise to Draft.
/// </summary>
[Operation("integrations.teams_apps.set_enabled", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetTeamsAppEnabledRequest : IOperation<SetTeamsAppEnabledResponse>
{
    [Key(0)] public required Guid AppId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public required bool Enabled { get; init; }
    public void Validate() => InstallationRules.Revision(AppId, ExpectedRevision);
}

/// <summary>
/// Removes one of the tenant's own Teams apps that no installation uses or used: its checks, pending installs, consent requests go with it, and its
/// secrets are deleted. Requests it received stay until delivery retention removes them.
/// </summary>
[Operation("integrations.teams_apps.remove", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record RemoveTeamsAppRequest : IOperation<RemoveTeamsAppResponse>
{
    [Key(0)] public required Guid AppId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate() => InstallationRules.Revision(AppId, ExpectedRevision);
}

[MessagePackObject]
public sealed record RemoveTeamsAppResponse
{
    [Key(0)] public required Guid AppId { get; init; }
}

/// <summary>
/// The app package an administrator uploads to Teams: <c>manifest.json</c> and the colour and outline icons in a ZIP file. Issuing it raises
/// the package's version when its content changed since the last package of the app, so the upload replaces an installed older package.
/// </summary>
[Operation("integrations.teams_apps.package", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsRead)]
[MessagePackObject]
public sealed record IssueTeamsAppPackageRequest : IOperation<IssueTeamsAppPackageResponse>
{
    [Key(0)] public required Guid AppId { get; init; }
    public void Validate() => LinkRules.Required(AppId, "An app");
}

[MessagePackObject]
public sealed record IssueTeamsAppPackageResponse
{
    [Key(0)] public required string FileName { get; init; }
    [Key(1)] public required byte[] Package { get; init; }
}

/// <summary>The name the Microsoft tenant gets in Corfedo, and the profile and repository selection a new installation starts with.</summary>
[MessagePackObject]
public sealed record TeamsBindingSettings
{
    public const int MaximumTenantNameLength = 64;

    [Key(0)] public required string TenantName { get; init; }
    [Key(1)] public required Guid ProfileId { get; init; }
    [Key(2)] public required IntegrationRepositorySelection Selection { get; init; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(TenantName) || TenantName.Length > MaximumTenantNameLength || TenantName.Trim() != TenantName
            || ProfileId == Guid.Empty || Selection is null)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"Adding to Microsoft Teams needs a tenant name of 1–{MaximumTenantNameLength} characters, a profile and a repository selection.");
        Selection.Validate();
    }
}

/// <summary>
/// Starts binding a Microsoft tenant to the caller's tenant through Entra admin consent: a pending binding bound to the caller and the app,
/// single-use, whose ID is the consent request's state. A direct binding is also bound to the browser session, lives ten minutes and
/// returns the admin consent address. A forwarded binding lives seven days and returns the consent link for a Microsoft administrator,
/// which the webhooks role serves without a Corfedo session. A tenant app binds only its home tenant.
/// </summary>
[Operation("integrations.teams_bindings.start", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite)]
[MessagePackObject]
public sealed record StartTeamsBindingRequest : IOperation<StartTeamsBindingResponse>
{
    [Key(0)] public required Guid AppId { get; init; }
    [Key(1)] public required TeamsBindingSettings Settings { get; init; }
    [Key(2)] public required bool Forwarded { get; init; }

    public void Validate()
    {
        LinkRules.Required(AppId, "An app");
        if (Settings is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "Adding to Microsoft Teams needs its settings.");
        Settings.Validate();
    }
}

[MessagePackObject]
public sealed record StartTeamsBindingResponse
{
    [Key(0)] public required Guid PendingBindingId { get; init; }
    /// <summary>The admin consent address of a direct binding, or the consent link of a forwarded one.</summary>
    [Key(1)] public required string Url { get; init; }
}

/// <summary>
/// Bound: a new installation, or the Microsoft tenant's existing installation of the app, which keeps its settings. Expired: the pending
/// binding expired, was used or does not exist. OtherSession: it was started in another session or by another administrator. Declined: the
/// Microsoft administrator declined consent. TenantMismatch: a tenant app's consent came from another Entra tenant. ConsentNotFound: Entra
/// issued no app token for the consenting tenant, so the app has no service principal there. TenantBoundToAnotherTenant: the Microsoft tenant
/// has an installation of the app for another Corfedo tenant, in any state. AppUnavailable: the app is not ready. EntraError: Entra refused
/// the consent or the token request, with its error code.
/// </summary>
public enum TeamsBindingOutcome
{
    Bound = 0,
    Expired = 1,
    OtherSession = 2,
    Declined = 3,
    TenantMismatch = 4,
    ConsentNotFound = 5,
    TenantBoundToAnotherTenant = 6,
    AppUnavailable = 7,
    EntraError = 8
}

/// <summary>The outcome of completing or confirming a binding.</summary>
[MessagePackObject]
public sealed record TeamsBindingResult
{
    [Key(0)] public required TeamsBindingOutcome Outcome { get; init; }
    [Key(1)] public Guid? InstallationId { get; init; }
    /// <summary>Entra's error code of a <see cref="TeamsBindingOutcome.EntraError"/> or <see cref="TeamsBindingOutcome.ConsentNotFound"/>.</summary>
    [Key(2)] public string? EntraErrorCode { get; init; }
}

[MessagePackObject]
public sealed record CompleteTeamsBindingResponse
{
    [Key(0)] public required TeamsBindingResult Result { get; init; }
}

[MessagePackObject]
public sealed record ConfirmTeamsBindingResponse
{
    [Key(0)] public required TeamsBindingResult Result { get; init; }
}

/// <summary>
/// Completes a direct binding from Entra's redirect: consumes the pending binding for its session and administrator only, checks the
/// consenting tenant (a tenant app's home tenant) and requests an app token from it, then creates the installation or keeps the existing one.
/// <see cref="Tenant"/> and <see cref="AdminConsent"/> are the redirect's query parameters, which nothing signs; the token request is the check.
/// An outcome that trying again would not change uses the pending binding; a refused token request or an app that is not ready leaves it to
/// try again while it is valid.
/// </summary>
[Operation("integrations.teams_bindings.complete", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite)]
[MessagePackObject]
public sealed record CompleteTeamsBindingRequest : IOperation<CompleteTeamsBindingResponse>
{
    public const int MaximumErrorLength = 256;

    [Key(0)] public required Guid PendingBindingId { get; init; }
    [Key(1)] public required bool AdminConsent { get; init; }
    [Key(2)] public Guid? Tenant { get; init; }
    /// <summary>Entra's <c>error</c> parameter when it returned one.</summary>
    [Key(3)] public string? Error { get; init; }

    public void Validate()
    {
        LinkRules.Required(PendingBindingId, "A pending binding");
        if (Error is { Length: 0 or > MaximumErrorLength } || (AdminConsent && (Tenant is null || Tenant == Guid.Empty)))
            throw new OperationFailure(FailureCode.InvalidArgument, "A granted consent names its tenant.");
    }
}

public enum TeamsBindingStatus { Waiting = 0, Granted = 1, Declined = 2, Confirmed = 3, Rejected = 4, Cancelled = 5, Expired = 6 }

/// <summary>A forwarded binding as the administrator who started it sees it.</summary>
[MessagePackObject]
public sealed record TeamsBindingView
{
    [Key(0)] public required Guid PendingBindingId { get; init; }
    [Key(1)] public required Guid AppId { get; init; }
    [Key(2)] public required string AppName { get; init; }
    [Key(3)] public required string TenantName { get; init; }
    [Key(4)] public required TeamsBindingStatus Status { get; init; }
    [Key(5)] public required DateTimeOffset CreatedAt { get; init; }
    [Key(6)] public required DateTimeOffset ExpiresAt { get; init; }
    /// <summary>The consent link to send to a Microsoft administrator.</summary>
    [Key(7)] public required string ConsentLink { get; init; }
    /// <summary>The Entra tenant that granted consent.</summary>
    [Key(8)] public Guid? ConsentTenantId { get; init; }
    [Key(9)] public DateTimeOffset? ConsentAt { get; init; }
    /// <summary>The installation a confirmed request created or kept.</summary>
    [Key(10)] public Guid? InstallationId { get; init; }
}

/// <summary>The caller's forwarded bindings that are waiting for consent or for confirmation, oldest first.</summary>
[Operation("integrations.teams_bindings.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite)]
[MessagePackObject]
public sealed record ListTeamsBindingsRequest : IOperation<ListTeamsBindingsResponse>
{
    public const int MaximumRequests = 50;
}

[MessagePackObject]
public sealed record ListTeamsBindingsResponse
{
    [Key(0)] public required IReadOnlyList<TeamsBindingView> Bindings { get; init; }
}

/// <summary>One of the caller's forwarded bindings.</summary>
[Operation("integrations.teams_bindings.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite)]
[MessagePackObject]
public sealed record GetTeamsBindingRequest : IOperation<GetTeamsBindingResponse>
{
    [Key(0)] public required Guid PendingBindingId { get; init; }
    public void Validate() => LinkRules.Required(PendingBindingId, "A pending binding");
}

[MessagePackObject]
public sealed record GetTeamsBindingResponse
{
    [Key(0)] public required TeamsBindingView Binding { get; init; }
}

/// <summary>
/// Confirms the consenting tenant of one of the caller's forwarded bindings: requests an app token from it, then creates the installation or
/// keeps the existing one, under the rules of <see cref="CompleteTeamsBindingRequest"/>.
/// </summary>
[Operation("integrations.teams_bindings.confirm", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite)]
[MessagePackObject]
public sealed record ConfirmTeamsBindingRequest : IOperation<ConfirmTeamsBindingResponse>
{
    [Key(0)] public required Guid PendingBindingId { get; init; }
    public void Validate() => LinkRules.Required(PendingBindingId, "A pending binding");
}

public enum TeamsBindingEnding { Rejected = 0, Cancelled = 1 }

/// <summary>Ends one of the caller's forwarded bindings without binding: rejects a granted consent, or cancels a request that waits for one.</summary>
[Operation("integrations.teams_bindings.end", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite)]
[MessagePackObject]
public sealed record EndTeamsBindingRequest : IOperation<EndTeamsBindingResponse>
{
    [Key(0)] public required Guid PendingBindingId { get; init; }
    [Key(1)] public required TeamsBindingEnding Ending { get; init; }

    public void Validate()
    {
        LinkRules.Required(PendingBindingId, "A pending binding");
        if (!Enum.IsDefined(Ending))
            throw new OperationFailure(FailureCode.InvalidArgument, "Reject or cancel the request.");
    }
}

[MessagePackObject]
public sealed record EndTeamsBindingResponse
{
    [Key(0)] public required TeamsBindingView Binding { get; init; }
}
