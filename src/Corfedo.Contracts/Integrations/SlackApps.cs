using System.Text.RegularExpressions;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Integrations;

public enum SlackAppKind { Deployment = 0, Tenant = 1 }

public enum SlackAppIngressMode { Http = 0, Socket = 1 }

public enum SlackAppStatus { Draft = 0, Ready = 1, Disabled = 2 }

internal static partial class SlackAppRules
{
    public const int MaximumNameLength = 35, MaximumSecretLength = 256;

    // Slack's app IDs start with A; client IDs are two numbers joined by a dot; signing secrets are 32 hexadecimal characters; app-level
    // tokens start with xapp-.
    [GeneratedRegex("^A[A-Z0-9]{1,31}$")] public static partial Regex AppId();
    [GeneratedRegex("^[0-9]{1,30}\\.[0-9]{1,30}$")] public static partial Regex ClientId();
    [GeneratedRegex("^[0-9a-f]{32}$")] public static partial Regex SigningSecret();
    [GeneratedRegex("^xapp-[A-Za-z0-9-]{1,250}$")] public static partial Regex AppToken();

    public static bool Secret(string? value) => value is null || (value.Length is > 0 and <= MaximumSecretLength && !value.Any(char.IsWhiteSpace));
}

[MessagePackObject]
public sealed record SlackAppSummary
{
    [Key(0)] public required Guid AppId { get; init; }
    [Key(1)] public required SlackAppKind Kind { get; init; }
    [Key(2)] public required string Name { get; init; }
    [Key(3)] public required SlackAppIngressMode Ingress { get; init; }
    [Key(4)] public string? SlackAppId { get; init; }
    [Key(5)] public required SlackAppStatus Status { get; init; }
    [Key(6)] public required long Revision { get; init; }
}

/// <summary>
/// A Slack app and its setup: which write-only credentials are set, the manifest to create a tenant app from, and the addresses Slack
/// calls. Credentials are never returned.
/// </summary>
[MessagePackObject]
public sealed record SlackAppDetail
{
    [Key(0)] public required SlackAppSummary Summary { get; init; }
    [Key(1)] public string? ClientId { get; init; }
    [Key(2)] public required bool ClientSecretSet { get; init; }
    [Key(3)] public required bool SigningSecretSet { get; init; }
    [Key(4)] public required bool AppTokenSet { get; init; }
    /// <summary>The app manifest as JSON, for tenant apps.</summary>
    [Key(5)] public string? Manifest { get; init; }
    /// <summary>The events and interactivity request URL, for apps with HTTP ingress.</summary>
    [Key(6)] public string? RequestUrl { get; init; }
    [Key(7)] public required string InstallRedirectUrl { get; init; }
    [Key(8)] public required string LinkRedirectUrl { get; init; }
    /// <summary>The latest check of the app's current app-level token or signing secret; absent before one.</summary>
    [Key(9)] public SlackAppCheckView? Check { get; init; }
}

/// <summary>
/// A credential check: the success and failure since the credential was set, each recorded when the outcome changed; the later one is the
/// current outcome. The failure code is Slack's, or <c>app_mismatch</c> for a token of another app.
/// </summary>
[MessagePackObject]
public sealed record SlackAppCheckView
{
    [Key(0)] public DateTimeOffset? SucceededAt { get; init; }
    [Key(1)] public DateTimeOffset? FailedAt { get; init; }
    [Key(2)] public string? FailureCode { get; init; }
}

/// <summary>The deployment's apps and the tenant's own apps.</summary>
[Operation("integrations.slack_apps.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsRead)]
[MessagePackObject]
public sealed record ListSlackAppsRequest : IOperation<ListSlackAppsResponse>
{
    public const int MaximumApps = 100;
}

[MessagePackObject]
public sealed record ListSlackAppsResponse
{
    [Key(0)] public required IReadOnlyList<SlackAppSummary> Apps { get; init; }
}

[Operation("integrations.slack_apps.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsRead)]
[MessagePackObject]
public sealed record GetSlackAppRequest : IOperation<GetSlackAppResponse>
{
    [Key(0)] public required Guid AppId { get; init; }
    public void Validate() => LinkRules.Required(AppId, "An app");
}

[MessagePackObject]
public sealed record GetSlackAppResponse
{
    [Key(0)] public required SlackAppDetail App { get; init; }
}

/// <summary>Creates a draft tenant app with the chosen ingress mode; its manifest is ready to create the app in Slack.</summary>
[Operation("integrations.slack_apps.create", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite)]
[MessagePackObject]
public sealed record CreateSlackAppRequest : IOperation<CreateSlackAppResponse>
{
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public required SlackAppIngressMode Ingress { get; init; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > SlackAppRules.MaximumNameLength || Name.Trim() != Name || !Enum.IsDefined(Ingress))
            throw new OperationFailure(FailureCode.InvalidArgument, $"An app has a name of 1–{SlackAppRules.MaximumNameLength} characters and an ingress mode.");
    }
}

/// <summary>
/// Sets a tenant app's Slack identity and credentials. Secrets are write-only: an omitted secret keeps the stored one. An app with HTTP
/// ingress becomes Ready once its app ID, client ID, client secret and signing secret are set; an app with Socket Mode ingress becomes Ready
/// once its app-level token is also checked by opening a connection.
/// </summary>
[Operation("integrations.slack_apps.set_credentials", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetSlackAppCredentialsRequest : IOperation<SetSlackAppCredentialsResponse>
{
    [Key(0)] public required Guid AppId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public required string SlackAppId { get; init; }
    [Key(3)] public required string ClientId { get; init; }
    [Key(4)] public string? ClientSecret { get; init; }
    [Key(5)] public string? SigningSecret { get; init; }
    [Key(6)] public string? AppToken { get; init; }

    public void Validate()
    {
        InstallationRules.Revision(AppId, ExpectedRevision);
        if (SlackAppId is null || !SlackAppRules.AppId().IsMatch(SlackAppId) || ClientId is null || !SlackAppRules.ClientId().IsMatch(ClientId)
            || !SlackAppRules.Secret(ClientSecret) || (SigningSecret is not null && !SlackAppRules.SigningSecret().IsMatch(SigningSecret))
            || (AppToken is not null && !SlackAppRules.AppToken().IsMatch(AppToken)))
            throw new OperationFailure(FailureCode.InvalidArgument,
                "Enter the app ID, client ID and client secret from the app's Basic Information page, and its signing secret or app-level token.");
    }

    public override string ToString() => nameof(SetSlackAppCredentialsRequest);
}

/// <summary>
/// Disables a tenant app: its ingress and delivery stop and cancellation of its installations' nonterminal runs is requested. Enabling
/// returns it to Ready, or to Draft when its credentials are incomplete.
/// </summary>
[Operation("integrations.slack_apps.set_enabled", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetSlackAppEnabledRequest : IOperation<SetSlackAppEnabledResponse>
{
    [Key(0)] public required Guid AppId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public required bool Enabled { get; init; }
    public void Validate() => InstallationRules.Revision(AppId, ExpectedRevision);
}

/// <summary>
/// Removes one of the tenant's own Slack apps that no installation uses or used: its checks, pending installs and Socket Mode leases go with it, and its
/// secrets are deleted. Requests it received stay until delivery retention removes them.
/// </summary>
[Operation("integrations.slack_apps.remove", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record RemoveSlackAppRequest : IOperation<RemoveSlackAppResponse>
{
    [Key(0)] public required Guid AppId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate() => InstallationRules.Revision(AppId, ExpectedRevision);
}

[MessagePackObject]
public sealed record RemoveSlackAppResponse
{
    [Key(0)] public required Guid AppId { get; init; }
}

[MessagePackObject]
public sealed record CreateSlackAppResponse
{
    [Key(0)] public required SlackAppDetail App { get; init; }
}

[MessagePackObject]
public sealed record SetSlackAppCredentialsResponse
{
    [Key(0)] public required SlackAppDetail App { get; init; }
}

[MessagePackObject]
public sealed record SetSlackAppEnabledResponse
{
    [Key(0)] public required SlackAppDetail App { get; init; }
}

/// <summary>The profile and repository selection a new installation starts with.</summary>
[MessagePackObject]
public sealed record SlackInstallSettings
{
    [Key(0)] public required Guid ProfileId { get; init; }
    [Key(1)] public required IntegrationRepositorySelection Selection { get; init; }

    public void Validate()
    {
        if (ProfileId == Guid.Empty || Selection is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "An install has a profile and a repository selection.");
        Selection.Validate();
    }
}

/// <summary>
/// Starts installing an app into a Slack workspace: a pending install bound to the caller, the browser session and the app, single-use and
/// valid for ten minutes, whose ID is the OAuth state of the returned authorization address. A tenant app installs only into its tenant.
/// A new installation starts with the settings, checked as an installation change checks them; without settings it starts with no profile
/// and all repositories. A reinstall keeps the installation's own settings.
/// </summary>
[Operation("integrations.slack_installs.start", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite)]
[MessagePackObject]
public sealed record StartSlackInstallRequest : IOperation<StartSlackInstallResponse>
{
    [Key(0)] public required Guid AppId { get; init; }
    [Key(1)] public SlackInstallSettings? Settings { get; init; }
    /// <summary>The installation to reconnect: Slack opens its workspace.</summary>
    [Key(2)] public Guid? InstallationId { get; init; }

    public void Validate()
    {
        LinkRules.Required(AppId, "An app");
        Settings?.Validate();
    }
}

[MessagePackObject]
public sealed record StartSlackInstallResponse
{
    [Key(0)] public required Guid PendingInstallId { get; init; }
    [Key(1)] public required string AuthorizationUrl { get; init; }
}

/// <summary>
/// Installed: a new installation, or the workspace's existing installation of the app reinstalled with its links and settings.
/// Expired: the pending install expired, was used or does not exist. OtherSession: it was started in another session or by another
/// administrator. AppMismatch, ScopeMissing, EnterpriseInstall: Slack's response names another app, lacks a required bot scope, or is an
/// organisation-wide install. WorkspaceBoundToAnotherTenant: the workspace has an installation of the app for another tenant, in any state.
/// AppUnavailable: the app is not ready. SlackError: Slack refused the exchange or the token check, with Slack's error code when it gave one.
/// </summary>
public enum SlackInstallOutcome
{
    Installed = 0,
    Expired = 1,
    OtherSession = 2,
    AppMismatch = 3,
    ScopeMissing = 4,
    EnterpriseInstall = 5,
    WorkspaceBoundToAnotherTenant = 6,
    AppUnavailable = 7,
    SlackError = 8
}

/// <summary>
/// Completes an install from Slack's redirect: consumes the pending install for its session and administrator only, exchanges the code
/// with <c>oauth.v2.access</c>, checks the app, scopes, bot user and team, confirms the token with <c>auth.test</c>, then creates or
/// reinstalls the installation. The bot token is stored only when the install succeeds.
/// </summary>
[Operation("integrations.slack_installs.complete", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite)]
[MessagePackObject]
public sealed record CompleteSlackInstallRequest : IOperation<CompleteSlackInstallResponse>
{
    [Key(0)] public required Guid PendingInstallId { get; init; }
    [Key(1)] public required string Code { get; init; }

    public void Validate()
    {
        LinkRules.Required(PendingInstallId, "A pending install");
        if (string.IsNullOrEmpty(Code) || Code.Length > LinkRules.MaximumCodeLength)
            throw new OperationFailure(FailureCode.InvalidArgument, $"An authorization code has 1–{LinkRules.MaximumCodeLength} characters.");
    }

    public override string ToString() => nameof(CompleteSlackInstallRequest);
}

[MessagePackObject]
public sealed record CompleteSlackInstallResponse
{
    [Key(0)] public required SlackInstallOutcome Outcome { get; init; }
    [Key(1)] public Guid? InstallationId { get; init; }
    /// <summary>Slack's error code of a <see cref="SlackInstallOutcome.SlackError"/>, when Slack gave one.</summary>
    [Key(2)] public string? SlackErrorCode { get; init; }
}
