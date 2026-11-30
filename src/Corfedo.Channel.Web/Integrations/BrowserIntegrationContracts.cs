using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of external account linking and Slack installs.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserIntegrationProvider>))]
public enum BrowserIntegrationProvider { Slack, Teams }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserLinkRequestStatus>))]
public enum BrowserLinkRequestStatus { Pending, Expired }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserLinkConfirmOutcome>))]
public enum BrowserLinkConfirmOutcome { Started, Expired, AlreadyLinked, ProviderUnavailable }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserLinkOutcome>))]
public enum BrowserLinkOutcome { Linked, Expired, OtherSession, IdentityMismatch, NotMember, AlreadyLinked, ProviderUnavailable }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSlackInstallOutcome>))]
public enum BrowserSlackInstallOutcome
{
    Installed, Expired, OtherSession, AppMismatch, ScopeMissing, EnterpriseInstall, WorkspaceBoundToAnotherTenant, AppUnavailable, SlackError
}

/// <summary>A pending link request: the external workspace and account that confirming it would link to the caller.</summary>
public sealed record BrowserLinkRequest
{
    public required Guid RequestId { get; init; }
    public required BrowserIntegrationProvider Provider { get; init; }
    public required string ExternalWorkspaceName { get; init; }
    public required string ExternalDisplayName { get; init; }
    public required BrowserLinkRequestStatus Status { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
}
/// <summary>Where the provider sign-in continues when the outcome is Started.</summary>
public sealed record BrowserLinkConfirmation
{
    public required BrowserLinkConfirmOutcome Outcome { get; init; }
    public string? AuthorizationUrl { get; init; }
}
public sealed record BrowserLinkCompletion
{
    public required BrowserLinkOutcome Outcome { get; init; }
    public BrowserAccountLink? Link { get; init; }
    /// <summary>The provider the link was for; null when the attempt or its request no longer exists.</summary>
    public BrowserIntegrationProvider? Provider { get; init; }
}
public sealed record BrowserLinkCompletionRequest
{
    public required string Code { get; init; }
}
public sealed record BrowserAccountLink
{
    public required Guid LinkId { get; init; }
    public required Guid InstallationId { get; init; }
    public required BrowserIntegrationProvider Provider { get; init; }
    public required string ExternalWorkspaceName { get; init; }
    public required string ExternalDisplayName { get; init; }
    public required DateTimeOffset LinkedAt { get; init; }
}
public sealed record BrowserAccountLinkList
{
    public required IReadOnlyList<BrowserAccountLink> Links { get; init; }
}
/// <summary>Starts an install; a new installation starts with the settings, and without them with no profile and all repositories.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserSlackInstallRequest
{
    public BrowserSlackInstallSettings? Settings { get; init; }
    /// <summary>The installation to reconnect: Slack opens its workspace.</summary>
    public Guid? InstallationId { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserSlackInstallSettings
{
    public required Guid ProfileId { get; init; }
    public required BrowserIntegrationSelectionMode SelectionMode { get; init; }
    public IReadOnlyList<string> RepositoryIds { get; init; } = [];
}
/// <summary>A started install: the browser continues at Slack's authorization address, whose state is the pending install.</summary>
public sealed record BrowserSlackInstallStart
{
    public required Guid PendingInstallId { get; init; }
    public required string AuthorizationUrl { get; init; }
}
public sealed record BrowserSlackInstallCompletionRequest
{
    public required string Code { get; init; }
}
/// <summary>The outcome of Slack's install redirect, with the installation when it was installed, or Slack's error code when Slack refused it.</summary>
public sealed record BrowserSlackInstallCompletion
{
    public required BrowserSlackInstallOutcome Outcome { get; init; }
    public Guid? InstallationId { get; init; }
    public string? SlackErrorCode { get; init; }
}

// Browser views of integration administration: installations, Slack apps, linked accounts and delivery health. Revisions and repository IDs
// are decimal strings.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserIntegrationStatus>))]
public enum BrowserIntegrationStatus { Active, Suspended, ReauthorizationRequired, Uninstalled }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserIntegrationSelectionMode>))]
public enum BrowserIntegrationSelectionMode { All, Only }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserIntegrationChannelMode>))]
public enum BrowserIntegrationChannelMode { Off, Selected, All }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSlackAppKind>))]
public enum BrowserSlackAppKind { Deployment, Tenant }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSlackAppIngress>))]
public enum BrowserSlackAppIngress { Http, Socket }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSlackAppStatus>))]
public enum BrowserSlackAppStatus { Draft, Ready, Disabled }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserIntegrationQuestionSource>))]
public enum BrowserIntegrationQuestionSource { DirectMessage = 1, ChannelMention = 2 }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserIntegrationQuestionStatus>))]
public enum BrowserIntegrationQuestionStatus { Received, Waiting, Answering, Answered, IncompleteAnswer, Stopped, ReplySent, NotAnswered }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserIntegrationQuestionReason>))]
public enum BrowserIntegrationQuestionReason
{
    Retrying, DeliveredAfterRetries, RunStopped, LimitReached, RunFailed, FinishedWithoutAnswer, DeliveryFailed, ProcessingFailed, InstallationSuspended,
    ReauthorizationRequired, AppDisabled, InstallationInactive, CannotPost, EmptyQuestion, NoResultRecorded, ConversationDeleted
}
/// <summary>Converted from <see cref="Corfedo.Contracts.Integrations.IntegrationReplyReason"/> by value, so each member keeps that enum's value.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserIntegrationReplyReason>))]
public enum BrowserIntegrationReplyReason
{
    LinkPrompt = 0, NoProfile = 1, ProfileUnavailable = 2, SpendingLimit = 3, DirectMessagesOnly = 4, ChannelNotSelected = 5, PermissionsMissing = 6
}

public sealed record BrowserIntegrationSummary
{
    public required Guid InstallationId { get; init; }
    public required BrowserIntegrationProvider Provider { get; init; }
    public required string ExternalWorkspaceId { get; init; }
    public required string ExternalWorkspaceName { get; init; }
    public required BrowserIntegrationStatus Status { get; init; }
    public required DateTimeOffset InstalledAt { get; init; }
    public required string Revision { get; init; }
    public DateTimeOffset? UninstalledAt { get; init; }
    /// <summary>The bot scopes the app needs that the installation was not granted; installing again grants them.</summary>
    public required IReadOnlyList<string> MissingScopes { get; init; }
    public required BrowserIntegrationApp App { get; init; }
    /// <summary>What the installation's recent requests show; null unless the installation is active and its app is not disabled.</summary>
    public BrowserIntegrationHealth? Health { get; init; }
}
/// <summary>
/// Whether no request has reached the installation in the two weeks since it was added, and the latest question when each of its three latest questions, or each of its
/// fewer, failed to be answered; null otherwise.
/// </summary>
public sealed record BrowserIntegrationHealth
{
    public required bool AwaitingFirstRequest { get; init; }
    public BrowserQuestionHealth? Unanswered { get; init; }
}
/// <summary>The app an installation answers through; a disabled app answers nobody, whatever the installation's status.</summary>
public sealed record BrowserIntegrationApp
{
    public required Guid AppId { get; init; }
    public required string Name { get; init; }
    /// <summary>The workspace's own app; otherwise the deployment provides it.</summary>
    public required bool Own { get; init; }
    public required bool Disabled { get; init; }
}
public sealed record BrowserIntegrationList
{
    public required IReadOnlyList<BrowserIntegrationSummary> Installations { get; init; }
}
/// <summary>The installation's profile as it is now: a restricted profile answers only its groups' members, a deleted one nobody.</summary>
public sealed record BrowserIntegrationProfile
{
    public required Guid ProfileId { get; init; }
    public required string Name { get; init; }
    public required bool Deleted { get; init; }
    public required bool RestrictedToGroups { get; init; }
    public required IReadOnlyList<string> Groups { get; init; }
}
public sealed record BrowserIntegrationRepository
{
    public required string RepositoryId { get; init; }
    public required string Name { get; init; }
}
/// <summary>The repositories the installation's runs may read. Repositories lists the selected ones the caller can see.</summary>
public sealed record BrowserIntegrationSelection
{
    public required BrowserIntegrationSelectionMode Mode { get; init; }
    public required IReadOnlyList<string> RepositoryIds { get; init; }
    public required IReadOnlyList<BrowserIntegrationRepository> Repositories { get; init; }
}
/// <summary>An installation's settings and state; credentials are never returned.</summary>
public sealed record BrowserIntegration
{
    public required BrowserIntegrationSummary Summary { get; init; }
    public required string BotUserId { get; init; }
    public required IReadOnlyList<string> Scopes { get; init; }
    public BrowserIntegrationProfile? Profile { get; init; }
    public required BrowserIntegrationSelection Selection { get; init; }
    /// <summary>The selected channels, each with its name when the selection was last saved.</summary>
    public required IReadOnlyList<BrowserIntegrationChannel> Channels { get; init; }
    public required BrowserIntegrationChannelMode ChannelMode { get; init; }
    public required Guid InstalledByActorId { get; init; }
    public string? InstalledByName { get; init; }
    public required int LinkedAccountCount { get; init; }
}
public sealed record BrowserIntegrationChannel
{
    public required string Id { get; init; }
    public required string Name { get; init; }
}
/// <summary>The channels the installation's app can see, in name order; Truncated when the workspace has more than are listed.</summary>
public sealed record BrowserIntegrationChannelList
{
    public required IReadOnlyList<BrowserWorkspaceChannel> Channels { get; init; }
    public required bool Truncated { get; init; }
}
public sealed record BrowserWorkspaceChannel
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required bool Private { get; init; }
    /// <summary>Whether the app is in the channel; mentions arrive only from channels it is in.</summary>
    public required bool Member { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserIntegrationChange
{
    public required string ExpectedRevision { get; init; }
    public Guid? ProfileId { get; init; }
    public required BrowserIntegrationSelectionMode SelectionMode { get; init; }
    public IReadOnlyList<string> RepositoryIds { get; init; } = [];
    public IReadOnlyList<BrowserIntegrationChannel> Channels { get; init; } = [];
    public BrowserIntegrationChannelMode ChannelMode { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserIntegrationStateChange
{
    public required string ExpectedRevision { get; init; }
}
public sealed record BrowserIntegrationLink
{
    public required Guid LinkId { get; init; }
    public required string ExternalDisplayName { get; init; }
    public required Guid ActorId { get; init; }
    public string? ActorName { get; init; }
    public required DateTimeOffset LinkedAt { get; init; }
}
public sealed record BrowserIntegrationLinkPage
{
    public required IReadOnlyList<BrowserIntegrationLink> Links { get; init; }
    public string? NextCursor { get; init; }
}
/// <summary>
/// Live Socket Mode connections (null for HTTP ingress), when the newest request of any kind was received (null when none is retained) and
/// the latest questions; no message content.
/// </summary>
public sealed record BrowserDeliveryHealth
{
    public int? SocketConnections { get; init; }
    public DateTimeOffset? LastEventAt { get; init; }
    public required IReadOnlyList<BrowserQuestionHealth> Questions { get; init; }
}
/// <summary>What became of a question: its status, the reason in its details, and the failed attempts or error code the reason names.</summary>
public sealed record BrowserQuestionHealth
{
    public required Guid InboundId { get; init; }
    public required DateTimeOffset ReceivedAt { get; init; }
    public required BrowserIntegrationQuestionSource Source { get; init; }
    public required BrowserIntegrationQuestionStatus Status { get; init; }
    public BrowserIntegrationQuestionReason? Reason { get; init; }
    /// <summary>Why a question with a reply sent got that reply.</summary>
    public BrowserIntegrationReplyReason? ReplyReason { get; init; }
    public required int Attempts { get; init; }
    public string? ErrorCode { get; init; }
    /// <summary>The run that answers or answered the question; null when no run was started for it.</summary>
    public Guid? RunId { get; init; }
    /// <summary>The name of the member whose question started the run; null when no run was started for it or the member has no name.</summary>
    public string? Person { get; init; }
    /// <summary>The provider's ID of the channel of a channel mention a run was started for.</summary>
    public string? ChannelId { get; init; }
    /// <summary>The name of that channel in the installation's selected channels; null when it is not among them.</summary>
    public string? ChannelName { get; init; }
}
public sealed record BrowserSlackAppSummary
{
    public required Guid AppId { get; init; }
    public required BrowserSlackAppKind Kind { get; init; }
    public required string Name { get; init; }
    public required BrowserSlackAppIngress Ingress { get; init; }
    public string? SlackAppId { get; init; }
    public required BrowserSlackAppStatus Status { get; init; }
    public required string Revision { get; init; }
}
public sealed record BrowserSlackAppList
{
    public required IReadOnlyList<BrowserSlackAppSummary> Apps { get; init; }
}
/// <summary>A Slack app's setup: which write-only credentials are set, the manifest of a tenant app and the addresses Slack calls.</summary>
public sealed record BrowserSlackApp
{
    public required BrowserSlackAppSummary Summary { get; init; }
    public string? ClientId { get; init; }
    public required bool ClientSecretSet { get; init; }
    public required bool SigningSecretSet { get; init; }
    public required bool AppTokenSet { get; init; }
    public string? Manifest { get; init; }
    public string? RequestUrl { get; init; }
    public required string InstallRedirectUrl { get; init; }
    public required string LinkRedirectUrl { get; init; }
    public BrowserSlackAppCheck? Check { get; init; }
}
/// <summary>The latest check of the app's current credential; the later of the two times is the current outcome.</summary>
public sealed record BrowserSlackAppCheck
{
    public DateTimeOffset? SucceededAt { get; init; }
    public DateTimeOffset? FailedAt { get; init; }
    public string? FailureCode { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserSlackAppCreate
{
    public required string Name { get; init; }
    public required BrowserSlackAppIngress Ingress { get; init; }
}
/// <summary>A tenant app's Slack identity and credentials; an omitted secret keeps the stored one.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserSlackAppCredentials
{
    public required string ExpectedRevision { get; init; }
    public required string SlackAppId { get; init; }
    public required string ClientId { get; init; }
    public string? ClientSecret { get; init; }
    public string? SigningSecret { get; init; }
    public string? AppToken { get; init; }

    public override string ToString() => nameof(BrowserSlackAppCredentials);
}
/// <summary>Removes an app at the revision the caller saw.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAppRemoval
{
    public required string ExpectedRevision { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserSlackAppEnabled
{
    public required string ExpectedRevision { get; init; }
    public required bool Enabled { get; init; }
}
