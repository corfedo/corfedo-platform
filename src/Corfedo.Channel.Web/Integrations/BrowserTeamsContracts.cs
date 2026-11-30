using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of Teams apps, of binding a Microsoft tenant through admin consent and of the settings only a Teams integration has.
// Revisions are strings, as for Slack apps.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserTeamsAppKind>))]
public enum BrowserTeamsAppKind { Deployment, Tenant }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserTeamsAppStatus>))]
public enum BrowserTeamsAppStatus { Draft, Ready, Disabled }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserTeamsCredential>))]
public enum BrowserTeamsCredential { Secret, Certificate }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserTeamsBindingOutcome>))]
public enum BrowserTeamsBindingOutcome
{
    Bound, Expired, OtherSession, Declined, TenantMismatch, ConsentNotFound, TenantBoundToAnotherTenant, AppUnavailable, EntraError
}
[JsonConverter(typeof(JsonStringEnumConverter<BrowserTeamsBindingStatus>))]
public enum BrowserTeamsBindingStatus { Waiting, Granted, Declined, Confirmed, Rejected, Cancelled, Expired }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserTeamsBindingEnding>))]
public enum BrowserTeamsBindingEnding { Rejected, Cancelled }

public sealed record BrowserTeamsAppSummary
{
    public required Guid AppId { get; init; }
    public required BrowserTeamsAppKind Kind { get; init; }
    public required string Name { get; init; }
    public Guid? ApplicationId { get; init; }
    public required BrowserTeamsAppStatus Status { get; init; }
    public required string Revision { get; init; }
}
public sealed record BrowserTeamsAppList
{
    public required IReadOnlyList<BrowserTeamsAppSummary> Apps { get; init; }
}
/// <summary>A Teams app's setup: its Entra identity, which credential is set, the addresses to register and the latest token request.</summary>
public sealed record BrowserTeamsApp
{
    public required BrowserTeamsAppSummary Summary { get; init; }
    public Guid? HomeTenantId { get; init; }
    public BrowserTeamsCredential? Credential { get; init; }
    public required string MessagingEndpoint { get; init; }
    public required string ConsentRedirectUrl { get; init; }
    public required string ForwardedConsentRedirectUrl { get; init; }
    public required string LinkRedirectUrl { get; init; }
    public BrowserTeamsAppCheck? Check { get; init; }
}
/// <summary>The latest token request with the app's current credential; the later of the two times is the current outcome.</summary>
public sealed record BrowserTeamsAppCheck
{
    public DateTimeOffset? SucceededAt { get; init; }
    public DateTimeOffset? FailedAt { get; init; }
    public string? FailureCode { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserTeamsAppCreate
{
    public required string Name { get; init; }
}
/// <summary>A tenant app's Entra identity and credential: a client secret, or a certificate as base64 with its password; an omitted credential keeps the stored one.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserTeamsAppCredentials
{
    public required string ExpectedRevision { get; init; }
    public required Guid ApplicationId { get; init; }
    public required Guid HomeTenantId { get; init; }
    public string? ClientSecret { get; init; }
    public string? Certificate { get; init; }
    public string? CertificatePassword { get; init; }

    public override string ToString() => nameof(BrowserTeamsAppCredentials);
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserTeamsAppEnabled
{
    public required string ExpectedRevision { get; init; }
    public required bool Enabled { get; init; }
}
/// <summary>Starts adding an app to a Microsoft tenant: directly through admin consent, or forwarded to a Microsoft administrator.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserTeamsBindingStart
{
    public required string TenantName { get; init; }
    public required Guid ProfileId { get; init; }
    public required BrowserIntegrationSelectionMode SelectionMode { get; init; }
    public IReadOnlyList<string> RepositoryIds { get; init; } = [];
    public required bool Forwarded { get; init; }
}
/// <summary>A started binding: the admin consent address of a direct one, the consent link of a forwarded one.</summary>
public sealed record BrowserTeamsBindingStarted
{
    public required Guid PendingBindingId { get; init; }
    public required string Url { get; init; }
}
/// <summary>Entra's admin consent redirect as the browser received it.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserTeamsBindingCompletionRequest
{
    public required bool AdminConsent { get; init; }
    public Guid? Tenant { get; init; }
    public string? Error { get; init; }
}
public sealed record BrowserTeamsBindingResult
{
    public required BrowserTeamsBindingOutcome Outcome { get; init; }
    public Guid? InstallationId { get; init; }
    public string? EntraErrorCode { get; init; }
}
/// <summary>A consent request forwarded to a Microsoft administrator, as the administrator who created it sees it.</summary>
public sealed record BrowserTeamsBinding
{
    public required Guid PendingBindingId { get; init; }
    public required Guid AppId { get; init; }
    public required string AppName { get; init; }
    public required string TenantName { get; init; }
    public required BrowserTeamsBindingStatus Status { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public required string ConsentLink { get; init; }
    public Guid? ConsentTenantId { get; init; }
    public DateTimeOffset? ConsentAt { get; init; }
    public Guid? InstallationId { get; init; }
}
public sealed record BrowserTeamsBindingList
{
    public required IReadOnlyList<BrowserTeamsBinding> Bindings { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserTeamsBindingEnd
{
    public required BrowserTeamsBindingEnding Ending { get; init; }
}
/// <summary>The settings only a Teams integration has.</summary>
public sealed record BrowserTeamsIntegration
{
    /// <summary>Whether each top-level message of a personal chat is answered in a thread under it.</summary>
    public required bool PersonalChatThreads { get; init; }
}
/// <summary>A change of a Teams integration's settings at the integration's revision.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserTeamsIntegrationChange
{
    public required string ExpectedRevision { get; init; }
    public required bool PersonalChatThreads { get; init; }
}
/// <summary>The integration at its new revision, and its Teams settings.</summary>
public sealed record BrowserTeamsIntegrationChanged
{
    public required BrowserIntegration Integration { get; init; }
    public required BrowserTeamsIntegration Teams { get; init; }
}
