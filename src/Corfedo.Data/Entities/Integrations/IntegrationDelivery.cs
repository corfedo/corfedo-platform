namespace Corfedo.Data.Entities.Integrations;

/// <summary>
/// Open: the run's answer is being delivered. Delivered: the delivery ended and its session moved on. Failed: the answer could not be delivered,
/// after the maximum failed attempts or a failure that cannot succeed when repeated, and its session moved on. Withdrawn: its conversation was
/// deleted before the answer was delivered, so delivery stopped and its session moved on.
/// </summary>
public enum IntegrationDeliveryState { Open = 0, Delivered = 1, Failed = 2, Withdrawn = 3 }

/// <summary>How the run of a delivered answer ended, as the delivery told the reader: completed, stopped, a limit reached, or failed.</summary>
public enum IntegrationRunEnding { Completed = 0, Stopped = 1, LimitReached = 2, Failed = 3 }

/// <summary>
/// The delivery of one run's answer to an external thread: the request it answers, as whom the run is read, the run's conversation, where the
/// answer goes, how far
/// the run's journal has been delivered and whether it ended. Relay processes hold open deliveries on the Corfedo Work lease source
/// <see cref="IntegrationDeliveryLeases"/>, whose columns are shadow properties: only the current lease holder changes one. How the answer is carried in the provider is the provider's own record, keyed by the run, such as
/// <see cref="SlackDelivery"/>. It records delivery progress, and with a delivered end what the reader was shown; it never decides or changes
/// the run's outcome. The run and its conversation are referenced by ID: the delivery is this area's record and stays after the AI area purges
/// them, until its own retention deletes it.
/// </summary>
public sealed class IntegrationDelivery
{
    public Guid RunId { get; set; }
    public Guid TenantId { get; set; }
    public Guid InstallationId { get; set; }
    /// <summary>The inbound request the run answers; its session is held until the delivery ends.</summary>
    public Guid InboundId { get; set; }
    /// <summary>The requester, as whom the relay reads the run.</summary>
    public Guid ActorId { get; set; }
    /// <summary>The run's conversation, the thread in Corfedo Web that links in the answer open.</summary>
    public Guid ConversationId { get; set; }
    public string ExternalChannelId { get; set; } = "";
    public string ExternalThreadId { get; set; } = "";
    /// <summary>The journal sequence delivered through, written by the lease holder's guarded commits.</summary>
    public long Cursor { get; set; }
    public IntegrationDeliveryState State { get; set; }
    /// <summary>The failed delivery attempts; a takeover or a shutdown is not one.</summary>
    public int Attempts { get; set; }
    /// <summary>The provider's error code, or Corfedo's, of the last failed attempt.</summary>
    public string? LastErrorCode { get; set; }
    public DateTimeOffset? LastFailedAt { get; set; }
    /// <summary>Whether answer text was delivered; set with a delivered end only.</summary>
    public bool? Answered { get; set; }
    /// <summary>How the run ended, as the delivered closing message said; set with a delivered end only.</summary>
    public IntegrationRunEnding? RunEnding { get; set; }
    /// <summary>The run's failure category from AI execution; set with a delivered end whose run failed, when it has one.</summary>
    public string? RunFailure { get; set; }
    /// <summary>When the conversation's deletion withdrew an open delivery; its lease holder then ends it as withdrawn.</summary>
    public DateTimeOffset? WithdrawnAt { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A file uploaded for a delivery, once per idempotency key; the external file ID is recorded once the upload completed.</summary>
public sealed class IntegrationDeliveryUpload
{
    public Guid TenantId { get; set; }
    public Guid RunId { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public string? ExternalFileId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// One external session of an installation, for Slack a thread and for Teams a conversation, whose thread is empty: the request whose run it
/// processes, at most one at a time. Requests arriving while one is active wait in <see cref="IntegrationSessionRequest"/>. The row exists only
/// while a request holds the session or waits in it.
/// </summary>
public sealed class IntegrationSession
{
    public Guid TenantId { get; set; }
    public Guid InstallationId { get; set; }
    public string ExternalChannelId { get; set; } = "";
    public string ExternalThreadId { get; set; } = "";
    public Guid? ActiveInboundId { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A request waiting for its session, with its processing message's content, processed in the order received.</summary>
public sealed class IntegrationSessionRequest
{
    public Guid InboundId { get; set; }
    public Guid TenantId { get; set; }
    public Guid InstallationId { get; set; }
    public string ExternalChannelId { get; set; } = "";
    public string ExternalThreadId { get; set; } = "";
    public Guid AppId { get; set; }
    public string Payload { get; set; } = "";
    public DateTimeOffset ReceivedAt { get; set; }
}

/// <summary>
/// Why a request got a reply only the requester sees instead of an answer: the link prompt of an unlinked user, no profile chosen, a profile
/// that was removed or the requester may not use, a spending limit, a channel the installation does not answer in (direct messages only, or
/// not among the selected channels), or bot scopes the installation was not granted.
/// </summary>
public enum IntegrationReplyReason
{
    LinkPrompt = 0, NoProfile = 1, ProfileUnavailable = 2, SpendingLimit = 3, DirectMessagesOnly = 4, ChannelNotSelected = 5, PermissionsMissing = 6
}

/// <summary>A reply that only the requester sees, posted once for an inbound request, with its reason.</summary>
public sealed class IntegrationInboundReply
{
    public Guid InboundId { get; set; }
    public Guid TenantId { get; set; }
    public IntegrationReplyReason Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// The claim of an external send that is sent at most once: the owner record's ID and the send step's name, inserted before the call. Only the
/// attempt that inserted it sends, and it is removed only when the provider answered that it did not take the message. Deleted with delivery
/// retention.
/// </summary>
public sealed class IntegrationSend
{
    public const int MaximumStepLength = 64;

    public Guid OwnerId { get; set; }
    public string Step { get; set; } = "";
    public Guid TenantId { get; set; }
    public DateTimeOffset StartedAt { get; set; }
}
