namespace Corfedo.Data.Entities.Integrations;

/// <summary>
/// The payload kinds an app's ingress records: Slack's events, block actions and slash commands, and Teams' activities; other interaction types
/// are not recorded.
/// </summary>
public enum IntegrationInboundKind { Event = 0, BlockActions = 1, SlashCommand = 2, Activity = 3 }

/// <summary>Where a question came from: a direct message to the app, or a mention of it in a channel.</summary>
public enum IntegrationQuestionSource { DirectMessage = 1, ChannelMention = 2 }

/// <summary>Why the processing of an inbound request ended without a result: it gave up after a failure, or it was claimed after it was abandoned.</summary>
public enum IntegrationInboundFailure { ProcessingFailed = 0, Abandoned = 1 }

/// <summary>
/// One inbound request of an app, recorded once per (app, kind, deduplication key): Slack's event ID for events and its trigger ID for
/// interactions and commands, Teams' conversation and activity IDs for activities. Its provider is set by ingress and never derived from the
/// app's records. The tenant and installation are set when ingress resolved them; a request of an unknown installation is
/// still recorded, for delivery health. <see cref="Question"/> is set for a request that asks the app something, as ingress read it from the
/// payload. The record is the work that processes the request (<see cref="IntegrationInboundLeases"/>): it is due from the transaction that
/// records it and holds the request body (<see cref="Payload"/>) until its processing ends, when the body is cleared. A processing that ends
/// without a result records its <see cref="Failure"/>, with the provider's or Corfedo's error code when it gave up.
/// </summary>
public sealed class IntegrationInboundRecord
{
    public const int MaximumFailureCodeLength = 64, MaximumDeduplicationKeyLength = 256;

    public Guid InboundId { get; set; }
    public Guid AppId { get; set; }
    public IntegrationProvider Provider { get; set; }
    public IntegrationInboundKind Kind { get; set; }
    public string DeduplicationKey { get; set; } = "";
    public Guid? TenantId { get; set; }
    public Guid? InstallationId { get; set; }
    public IntegrationQuestionSource? Question { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public string? Payload { get; set; }
    public IntegrationInboundFailure? Failure { get; set; }
    public string? FailureCode { get; set; }
}

/// <summary>
/// Why a question got no answer and no reply: the installation was suspended or requires reauthorization, its app was disabled or is not
/// ready, the installation stopped being eligible before the run started, the app may not post, or the question was empty once the mention
/// was removed. A processing that gave up records its failure on the request instead (<see cref="IntegrationInboundRecord.Failure"/>).
/// </summary>
public enum IntegrationUnansweredReason
{
    InstallationSuspended = 1, ReauthorizationRequired = 2, AppDisabled = 3, InstallationInactive = 4, CannotPost = 5, EmptyQuestion = 6
}

/// <summary>
/// A question processing left without an answer or a reply, with the reason. Processing it again replaces the row when it ends without an
/// answer again; when it leads to a reply or a delivery, that shows instead. It is deleted with its request.
/// </summary>
public sealed class IntegrationInboundUnanswered
{
    public Guid InboundId { get; set; }
    public IntegrationUnansweredReason Reason { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
}
