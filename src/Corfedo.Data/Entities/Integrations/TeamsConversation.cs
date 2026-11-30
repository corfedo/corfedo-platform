namespace Corfedo.Data.Entities.Integrations;

/// <summary>The Teams limits of the provider's records.</summary>
public static class TeamsLimits
{
    public const int MaximumServiceUrlLength = 512, MaximumUserIdLength = 128;
}

/// <summary>Where the agent was added: a group chat or a team, whose ID is its General channel's.</summary>
public enum TeamsMembershipKind { GroupChat = 0, Team = 1 }

/// <summary>
/// A group chat or team a Teams installation's agent was added to, from its <c>installationUpdate</c>: the conversation ID (a team's is its
/// General channel's), the <c>serviceUrl</c> of its activities, and when the agent was added and, after a later remove, removed. Personal chats
/// are not recorded. A removed one is answered no more and its open deliveries end; a team's name is read from Teams when its channels are listed.
/// </summary>
public sealed class TeamsConversation
{
    public Guid TenantId { get; set; }
    public Guid InstallationId { get; set; }
    public string ConversationId { get; set; } = "";
    public TeamsMembershipKind Kind { get; set; }
    public string ServiceUrl { get; set; } = "";
    public DateTimeOffset AddedAt { get; set; }
    public DateTimeOffset? RemovedAt { get; set; }
}

/// <summary>
/// The Teams part of an <see cref="IntegrationLinkRequest"/>, 1:1 by request ID: the requester's Teams user ID, the <c>serviceUrl</c> of the
/// prompt's conversation and whether the prompt is a targeted message, which is edited as one.
/// </summary>
public sealed class TeamsLinkPrompt
{
    public Guid RequestId { get; set; }
    public Guid TenantId { get; set; }
    public string UserId { get; set; } = "";
    public string ServiceUrl { get; set; } = "";
    public bool Targeted { get; set; }
}

/// <summary>
/// How a Teams installation's app reaches a person who linked their account in a 1:1 chat, by the person's Entra object ID (the link's external
/// user ID): their Teams user ID and the <c>serviceUrl</c> of the conversation they linked from. Recorded when a link is made and kept with the
/// installation, so it outlives a removed link and its notice can still be sent.
/// </summary>
public sealed class TeamsUserAddress
{
    public Guid TenantId { get; set; }
    public Guid InstallationId { get; set; }
    public string ExternalUserId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string ServiceUrl { get; set; } = "";
    public DateTimeOffset RecordedAt { get; set; }
}

/// <summary>The kind of conversation a Teams request came from; a Microsoft 365 Copilot conversation is answered as a personal chat.</summary>
public enum TeamsConversationKind { Personal = 0, GroupChat = 1, Channel = 2, Copilot = 3 }

/// <summary>
/// Where a Teams delivery's answer stands. Pending: nothing was sent. Starting: a stream may have been opened or, in a personal chat thread,
/// a progress message posted; its ID is not known. Streaming: the stream with the known ID is open. LongRun: the stream, if any, was
/// finalized and the run continues in a progress message, whose ID is known; the answer follows as messages. Finished: the answer, or the
/// run's outcome, is shown in full and nothing more is sent.
/// </summary>
public enum TeamsDeliveryState { Pending = 0, Starting = 1, Streaming = 2, LongRun = 3, Finished = 4 }

/// <summary>
/// How one <see cref="IntegrationDelivery"/> reaches Teams: the requester's Teams user ID and name, the ID of the message that asked, which every
/// activity of the answer replies to, the conversation's <c>serviceUrl</c> and kind, and the team of a channel, by which a removal from the team
/// ends the delivery; and the relay's state: the stream's ID, the last sequence
/// number sent in it and when it opened, the progress message's ID and how many answer messages were posted.
/// </summary>
public sealed class TeamsDelivery
{
    public const int MaximumRecipientNameLength = 256, MaximumActivityIdLength = 64;

    public Guid RunId { get; set; }
    public Guid TenantId { get; set; }
    public string RecipientUserId { get; set; } = "";
    public string RecipientName { get; set; } = "";
    public string? RequestActivityId { get; set; }
    public string ServiceUrl { get; set; } = "";
    public TeamsConversationKind Kind { get; set; }
    public string? TeamId { get; set; }
    public TeamsDeliveryState State { get; set; }
    public string? StreamId { get; set; }
    public int StreamSequence { get; set; }
    public DateTimeOffset? StreamStartedAt { get; set; }
    public string? ProgressMessageId { get; set; }
    public int AnswerMessages { get; set; }
}
