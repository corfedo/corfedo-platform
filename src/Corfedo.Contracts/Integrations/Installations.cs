using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Integrations;

public enum IntegrationProviderKind { Slack = 1, Teams = 2 }

public enum IntegrationInstallationStatus { Active = 0, Suspended = 1, ReauthorizationRequired = 2, Uninstalled = 3 }

public enum IntegrationSelectionMode { All = 0, Only = 1 }

/// <summary>Where an installation answers mentions besides direct messages: nowhere, in the selected channels, or in every channel the app is in.</summary>
public enum IntegrationChannelMode { Off = 0, Selected = 1, All = 2 }

/// <summary>A selected channel: its provider ID, which requests match, and its name when the selection was last saved.</summary>
[MessagePackObject]
public sealed record IntegrationChannel
{
    /// <summary>Teams names a channel "team / channel": a team name takes up to 256 characters and a channel name up to 50.</summary>
    public const int MaximumNameLength = 320;

    [Key(0)] public required string Id { get; init; }
    [Key(1)] public required string Name { get; init; }
}

/// <summary>The repositories every run started through an installation may read: all, or only the listed ones.</summary>
[MessagePackObject]
public sealed record IntegrationRepositorySelection
{
    public const int MaximumRepositories = 1000;

    [Key(0)] public IntegrationSelectionMode Mode { get; init; }
    [Key(1)] public IReadOnlyList<long> RepositoryIds { get; init; } = [];

    public void Validate()
    {
        if (!Enum.IsDefined(Mode) || RepositoryIds is null || RepositoryIds.Any(x => x <= 0) || RepositoryIds.Distinct().Count() != RepositoryIds.Count
            || (Mode == IntegrationSelectionMode.All && RepositoryIds.Count != 0)
            || (Mode == IntegrationSelectionMode.Only && RepositoryIds.Count is 0 or > MaximumRepositories))
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"A selection is all repositories, or 1–{MaximumRepositories} distinct repositories.");
    }
}

internal static class InstallationRules
{
    public const int MaximumChannels = 200, MaximumChannelLength = 256;

    /// <summary>Slack channel IDs are letters and digits; Teams channel IDs take the form <c>19:…@thread.tacv2</c>.</summary>
    public static bool ChannelId(string? id) =>
        id is { Length: > 0 and <= MaximumChannelLength } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '@' or '.' or '_' or '-');

    public static void Revision(Guid installationId, long expectedRevision)
    {
        if (installationId == Guid.Empty || expectedRevision <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "An installation and its expected revision are required.");
    }
}

/// <summary>The tenant's installed integrations, or with <see cref="Uninstalled"/> its uninstalled ones, most recently installed first.</summary>
[Operation("integrations.installations.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsRead)]
[MessagePackObject]
public sealed record ListIntegrationInstallationsRequest : IOperation<ListIntegrationInstallationsResponse>
{
    public const int MaximumInstallations = 200;

    [Key(0)] public bool Uninstalled { get; init; }
}

[MessagePackObject]
public sealed record ListIntegrationInstallationsResponse
{
    [Key(0)] public required IReadOnlyList<IntegrationInstallationSummary> Installations { get; init; }
}

[MessagePackObject]
public sealed record IntegrationInstallationSummary
{
    [Key(0)] public required Guid InstallationId { get; init; }
    [Key(1)] public required IntegrationProviderKind Provider { get; init; }
    [Key(2)] public required string ExternalWorkspaceId { get; init; }
    [Key(3)] public required string ExternalWorkspaceName { get; init; }
    [Key(4)] public required IntegrationInstallationStatus Status { get; init; }
    [Key(5)] public required DateTimeOffset InstalledAt { get; init; }
    [Key(6)] public required long Revision { get; init; }
    [Key(7)] public DateTimeOffset? UninstalledAt { get; init; }
    /// <summary>The bot scopes the app needs that the installation was not granted; installing again grants them.</summary>
    [Key(8)] public required IReadOnlyList<string> MissingScopes { get; init; }
    [Key(9)] public required IntegrationInstallationApp App { get; init; }
    /// <summary>What the installation's recent requests show; null unless the installation is active and its app is not disabled.</summary>
    [Key(10)] public IntegrationInstallationHealth? Health { get; init; }
}

/// <summary>What an active installation's recent requests show.</summary>
[MessagePackObject]
public sealed record IntegrationInstallationHealth
{
    /// <summary>Whether no request of any kind has reached the installation in the two weeks since it was added.</summary>
    [Key(0)] public required bool AwaitingFirstRequest { get; init; }
    /// <summary>
    /// The latest question, when each of the installation's three latest questions, or each of its fewer, got no answer or an incomplete one
    /// because its delivery, its processing or its run failed, the run reached a limit or finished without an answer, nothing was recorded,
    /// or the app could not post. Null otherwise.
    /// </summary>
    [Key(1)] public IntegrationQuestionHealth? Unanswered { get; init; }
}

/// <summary>The app an installation answers through; a disabled app answers nobody, whatever the installation's status.</summary>
[MessagePackObject]
public sealed record IntegrationInstallationApp
{
    [Key(0)] public required Guid AppId { get; init; }
    [Key(1)] public required string Name { get; init; }
    /// <summary>The tenant's own app; otherwise the deployment provides it.</summary>
    [Key(2)] public required bool Own { get; init; }
    [Key(3)] public required bool Disabled { get; init; }
}

[Operation("integrations.installations.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsRead)]
[MessagePackObject]
public sealed record GetIntegrationInstallationRequest : IOperation<GetIntegrationInstallationResponse>
{
    [Key(0)] public required Guid InstallationId { get; init; }

    public void Validate()
    {
        if (InstallationId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "An installation is required.");
    }
}

[MessagePackObject]
public sealed record GetIntegrationInstallationResponse
{
    [Key(0)] public required IntegrationInstallationDetail Installation { get; init; }
}

/// <summary>An installation's settings and state. Credentials are write-only and never returned.</summary>
[MessagePackObject]
public sealed record IntegrationInstallationDetail
{
    [Key(0)] public required IntegrationInstallationSummary Summary { get; init; }
    [Key(1)] public required string BotUserId { get; init; }
    [Key(2)] public required IReadOnlyList<string> Scopes { get; init; }
    /// <summary>The profile the installation's runs use; null when none is chosen.</summary>
    [Key(3)] public IntegrationProfileSummary? Profile { get; init; }
    [Key(4)] public required IntegrationRepositorySelection Selection { get; init; }
    [Key(5)] public required IReadOnlyList<IntegrationChannel> Channels { get; init; }
    [Key(6)] public required IntegrationChannelMode ChannelMode { get; init; }
    [Key(7)] public required Guid InstalledByActorId { get; init; }
    [Key(8)] public required int LinkedAccountCount { get; init; }
    /// <summary>The installing administrator's name in the workspace; null when it has none or they are no longer a member.</summary>
    [Key(9)] public string? InstalledByName { get; init; }
    /// <summary>The selected repositories the caller can see, in name order; the others in the selection are not named.</summary>
    [Key(10)] public required IReadOnlyList<IntegrationSelectedRepository> SelectedRepositories { get; init; }
}

[MessagePackObject]
public sealed record IntegrationSelectedRepository
{
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string Name { get; init; }
}

/// <summary>
/// The profile an installation uses, as it is now. The profile grants no access: a run starts only for a linked user who may use it, so a
/// profile restricted to groups answers only their members, and a deleted profile answers nobody until another is chosen.
/// </summary>
[MessagePackObject]
public sealed record IntegrationProfileSummary
{
    [Key(0)] public required Guid ProfileId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required bool Deleted { get; init; }
    /// <summary>Whether only members of <see cref="Groups"/> may use the profile.</summary>
    [Key(3)] public required bool RestrictedToGroups { get; init; }
    /// <summary>The names of the groups a restricted profile is available to, in name order.</summary>
    [Key(4)] public required IReadOnlyList<string> Groups { get; init; }
}

/// <summary>
/// Changes the installation's profile, repository selection, selected channels and channel mode. Changes apply to runs started afterwards;
/// narrowing the selection starts new conversations for later requests.
/// </summary>
[Operation("integrations.installations.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ChangeIntegrationInstallationRequest : IOperation<ChangeIntegrationInstallationResponse>
{
    [Key(0)] public required Guid InstallationId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public Guid? ProfileId { get; init; }
    [Key(3)] public required IntegrationRepositorySelection Selection { get; init; }
    [Key(4)] public IReadOnlyList<IntegrationChannel> Channels { get; init; } = [];
    [Key(5)] public IntegrationChannelMode ChannelMode { get; init; }

    public void Validate()
    {
        InstallationRules.Revision(InstallationId, ExpectedRevision);
        if (ProfileId == Guid.Empty || Selection is null || !Enum.IsDefined(ChannelMode) || Channels is null || Channels.Count > InstallationRules.MaximumChannels
            || Channels.Any(x => x is null || !InstallationRules.ChannelId(x.Id)
                || string.IsNullOrWhiteSpace(x.Name) || x.Name.Length > IntegrationChannel.MaximumNameLength)
            || Channels.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != Channels.Count)
            throw new OperationFailure(FailureCode.InvalidArgument,
                $"An installation selects at most {InstallationRules.MaximumChannels} distinct channels, each a channel ID with a name of up to {IntegrationChannel.MaximumNameLength} characters.");
        Selection.Validate();
    }
}

[MessagePackObject]
public sealed record ChangeIntegrationInstallationResponse
{
    [Key(0)] public required IntegrationInstallationDetail Installation { get; init; }
}

/// <summary>Suspends an active installation: it starts no work, and cancellation of its nonterminal runs is requested.</summary>
[Operation("integrations.installations.suspend", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SuspendIntegrationInstallationRequest : IOperation<SuspendIntegrationInstallationResponse>
{
    [Key(0)] public required Guid InstallationId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate() => InstallationRules.Revision(InstallationId, ExpectedRevision);
}

[MessagePackObject]
public sealed record SuspendIntegrationInstallationResponse
{
    [Key(0)] public required IntegrationInstallationDetail Installation { get; init; }
}

/// <summary>Returns a suspended installation to active.</summary>
[Operation("integrations.installations.resume", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ResumeIntegrationInstallationRequest : IOperation<ResumeIntegrationInstallationResponse>
{
    [Key(0)] public required Guid InstallationId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate() => InstallationRules.Revision(InstallationId, ExpectedRevision);
}

[MessagePackObject]
public sealed record ResumeIntegrationInstallationResponse
{
    [Key(0)] public required IntegrationInstallationDetail Installation { get; init; }
}

/// <summary>
/// Uninstalls an installation, which is final: its credentials, linked accounts, pending link requests and conversation bindings are
/// removed, and cancellation of its nonterminal runs is requested. A later install creates a new installation.
/// </summary>
[Operation("integrations.installations.uninstall", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record UninstallIntegrationInstallationRequest : IOperation<UninstallIntegrationInstallationResponse>
{
    [Key(0)] public required Guid InstallationId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate() => InstallationRules.Revision(InstallationId, ExpectedRevision);
}

[MessagePackObject]
public sealed record UninstallIntegrationInstallationResponse
{
    [Key(0)] public required IntegrationInstallationDetail Installation { get; init; }
}

/// <summary>
/// An installation's delivery health: the app's live Socket Mode connections, when it last received anything, and its most recent questions
/// with what became of each. No message content is returned.
/// </summary>
[Operation("integrations.installations.delivery_health", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsRead)]
[MessagePackObject]
public sealed record GetIntegrationDeliveryHealthRequest : IOperation<GetIntegrationDeliveryHealthResponse>
{
    public const int MaximumEntries = 50;

    [Key(0)] public required Guid InstallationId { get; init; }

    public void Validate()
    {
        if (InstallationId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "An installation is required.");
    }
}

/// <summary>
/// The channels an installation can answer in, for choosing them: the provider workspace's channels its app can see, including channels
/// shared with other organizations and excluding archived ones, in name order, read through the installation's credential while it is eligible.
/// </summary>
[Operation("integrations.installations.channels.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.IntegrationsWrite)]
[MessagePackObject]
public sealed record ListIntegrationChannelsRequest : IOperation<ListIntegrationChannelsResponse>
{
    public const int MaximumChannels = 5000;

    [Key(0)] public required Guid InstallationId { get; init; }

    public void Validate()
    {
        if (InstallationId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "An installation is required.");
    }
}

[MessagePackObject]
public sealed record ListIntegrationChannelsResponse
{
    [Key(0)] public required IReadOnlyList<IntegrationWorkspaceChannel> Channels { get; init; }
    /// <summary>Whether the workspace has more than <see cref="ListIntegrationChannelsRequest.MaximumChannels"/> channels, which are not listed.</summary>
    [Key(1)] public required bool Truncated { get; init; }
}

[MessagePackObject]
public sealed record IntegrationWorkspaceChannel
{
    [Key(0)] public required string Id { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required bool Private { get; init; }
    /// <summary>Whether the app is in the channel; the provider sends mentions only from channels the app is in.</summary>
    [Key(3)] public required bool Member { get; init; }
}

[MessagePackObject]
public sealed record GetIntegrationDeliveryHealthResponse
{
    /// <summary>The app's Socket Mode connections; null when the app receives requests over HTTP.</summary>
    [Key(0)] public IntegrationSocketHealth? Socket { get; init; }
    /// <summary>When the newest inbound request of any kind was received; null when none is retained.</summary>
    [Key(1)] public DateTimeOffset? LastEventAt { get; init; }
    /// <summary>The most recent questions, newest first.</summary>
    [Key(2)] public required IReadOnlyList<IntegrationQuestionHealth> Questions { get; init; }
}

[MessagePackObject]
public sealed record IntegrationSocketHealth
{
    /// <summary>The connection slots a process holds now.</summary>
    [Key(0)] public required int Connections { get; init; }
}

/// <summary>Where a question came from: a direct message to the app, or a mention of it in a channel.</summary>
public enum IntegrationQuestionSource { DirectMessage = 1, ChannelMention = 2 }

/// <summary>
/// What became of a question. Received: no result yet, within the processing window. Waiting: behind an earlier question in its thread.
/// Answering: its answer is being delivered. Answered: answer text was delivered and the run completed. IncompleteAnswer: answer text was
/// delivered, then the run stopped, reached a limit or failed. Stopped: the run was stopped before any answer, or delivery stopped because the
/// conversation was deleted (reason ConversationDeleted). ReplySent: only a reply the
/// requester sees was posted (<see cref="IntegrationQuestionHealth.ReplyReason"/>). NotAnswered: see <see cref="IntegrationQuestionHealth.Reason"/>.
/// </summary>
public enum IntegrationQuestionStatus
{
    Received = 0,
    Waiting = 1,
    Answering = 2,
    Answered = 3,
    IncompleteAnswer = 4,
    Stopped = 5,
    ReplySent = 6,
    NotAnswered = 7
}

/// <summary>
/// The details of a question's status. Retrying: the delivery is open after failed attempts. DeliveredAfterRetries: answered after failed
/// attempts. RunStopped, LimitReached, RunFailed: how the run ended after or without answer text. FinishedWithoutAnswer: the run completed
/// without answer text. DeliveryFailed: the answer could not be delivered. ProcessingFailed: processing the question gave up.
/// InstallationSuspended, ReauthorizationRequired, AppDisabled, InstallationInactive, CannotPost, EmptyQuestion: why processing left it
/// without an answer or a reply. NoResultRecorded: nothing was recorded within the processing window. ConversationDeleted: delivery stopped
/// because the conversation was deleted before the answer was delivered.
/// </summary>
public enum IntegrationQuestionReason
{
    Retrying = 0,
    DeliveredAfterRetries = 1,
    RunStopped = 2,
    LimitReached = 3,
    RunFailed = 4,
    FinishedWithoutAnswer = 5,
    DeliveryFailed = 6,
    ProcessingFailed = 7,
    InstallationSuspended = 8,
    ReauthorizationRequired = 9,
    AppDisabled = 10,
    InstallationInactive = 11,
    CannotPost = 12,
    EmptyQuestion = 13,
    NoResultRecorded = 14,
    ConversationDeleted = 15
}

/// <summary>
/// Why a request got a reply only the requester sees: the link prompt of an unlinked user, no profile chosen, a profile that was removed or
/// the requester may not use, a spending limit, a channel the installation does not answer in (direct messages only, or not among the
/// selected channels), or bot scopes the installation was not granted.
/// </summary>
public enum IntegrationReplyReason
{
    LinkPrompt = 0,
    NoProfile = 1,
    ProfileUnavailable = 2,
    SpendingLimit = 3,
    DirectMessagesOnly = 4,
    ChannelNotSelected = 5,
    PermissionsMissing = 6
}

[MessagePackObject]
public sealed record IntegrationQuestionHealth
{
    [Key(0)] public required Guid InboundId { get; init; }
    [Key(1)] public required DateTimeOffset ReceivedAt { get; init; }
    [Key(2)] public required IntegrationQuestionSource Source { get; init; }
    [Key(3)] public required IntegrationQuestionStatus Status { get; init; }
    [Key(4)] public IntegrationQuestionReason? Reason { get; init; }
    /// <summary>The reason of a <see cref="IntegrationQuestionStatus.ReplySent"/> question.</summary>
    [Key(5)] public IntegrationReplyReason? ReplyReason { get; init; }
    /// <summary>The failed delivery attempts, for <see cref="IntegrationQuestionReason.Retrying"/> and <see cref="IntegrationQuestionReason.DeliveredAfterRetries"/>.</summary>
    [Key(6)] public int Attempts { get; init; }
    /// <summary>
    /// The provider's or Corfedo's error code: the last failed attempt's while retrying, the delivery's when it failed, or the processing's
    /// when it gave up; for <see cref="IntegrationQuestionReason.RunFailed"/>, the run's failure category from AI execution.
    /// </summary>
    [Key(7)] public string? ErrorCode { get; init; }
    /// <summary>The run that answers or answered the question; null when no run was started for it.</summary>
    [Key(8)] public Guid? RunId { get; init; }
    /// <summary>The name of the member whose question started the run; null when no run was started for it or the member has no name.</summary>
    [Key(9)] public string? Person { get; init; }
    /// <summary>The provider's ID of the channel of a <see cref="IntegrationQuestionSource.ChannelMention"/> a run was started for.</summary>
    [Key(10)] public string? ChannelId { get; init; }
    /// <summary>The name of that channel in the installation's selected channels; null when it is not among them.</summary>
    [Key(11)] public string? ChannelName { get; init; }
}

/// <summary>
/// Published, in the transaction of the change, when an installation stops being eligible: suspension, uninstall, reauthorization, app disable
/// or deployment-app removal. <see cref="Revision"/> is the installation's revision after the change; the AI area refuses run starts and
/// cancels unfinished runs through the installation at or below it.
/// </summary>
[Message("integrations.installation_revoked")]
public sealed record IntegrationInstallationRevoked : IEvent
{
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
    public required long Revision { get; init; }
}

/// <summary>
/// Asks the integrations role to bring a link request's prompt up to date: published when the link is created, in its transaction, and
/// scheduled for the request's expiry when the prompt is posted.
/// </summary>
[Message("integrations.link_prompt_update")]
public sealed record IntegrationLinkPromptUpdate : IEvent
{
    public required Guid TenantId { get; init; }
    public required Guid RequestId { get; init; }
}

/// <summary>Why an external account link was removed, for the notice its person gets.</summary>
public enum IntegrationUnlinkCause { Person = 0, Administrator = 1, MembershipEnded = 2 }

/// <summary>
/// Asks the integrations role to tell a person in the provider that their Corfedo account is no longer linked: published, in the removal's
/// transaction, when the person removes their link, when an administrator removes it, and when the link goes with the person's membership.
/// Removing the integration and Slack's revocation of the person's tokens remove links without one. <see cref="EventId"/> names the removal,
/// so a repeated delivery of the event sends its notice at most once.
/// </summary>
[Message("integrations.account_unlinked")]
public sealed record IntegrationAccountUnlinked : IEvent
{
    public required Guid EventId { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
    public required string ExternalUserId { get; init; }
    public required IntegrationUnlinkCause Cause { get; init; }
}

/// <summary>The payload kinds an app's ingress records: Slack's events, block actions and slash commands, and Teams' activities.</summary>
public enum IntegrationInboundKind { Event = 0, BlockActions = 1, SlashCommand = 2, Activity = 3 }

/// <summary>
/// An inbound request as ingress received it, with its provider, the tenant of the app when it has one and the provider workspace it came from.
/// </summary>
public sealed record InboundRequest
{
    public const int MaximumDeduplicationKeyLength = 256;

    public required Guid AppId { get; init; }
    public required IntegrationProviderKind Provider { get; init; }
    public required IntegrationInboundKind Kind { get; init; }
    /// <summary>
    /// Slack's event ID for events and its trigger ID for interactions and commands; for Teams activities the conversation ID and the activity ID.
    /// </summary>
    public required string DeduplicationKey { get; init; }
    public Guid? TenantId { get; init; }
    public string? ExternalWorkspaceId { get; init; }
    /// <summary>Where the request's question came from; null for a request that asks nothing.</summary>
    public IntegrationQuestionSource? Question { get; init; }
    /// <summary>The provider's request body as received.</summary>
    public required string Payload { get; init; }
}

/// <summary>
/// Records a request that reached a request URL of the webhooks role in Integration delivery's inbox. An installation operation: the app's
/// tenant is data of the request, and a deployment app has none, so its record takes the tenant from the installation. Returns whether the
/// request was new.
/// </summary>
[Operation("integrations.inbox.record", PlatformRole.Webhooks)]
public sealed record RecordInboundRequest : IInstallationOperation<bool>
{
    public required InboundRequest Request { get; init; }
}
