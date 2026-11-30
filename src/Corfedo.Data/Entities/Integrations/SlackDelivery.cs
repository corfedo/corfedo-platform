namespace Corfedo.Data.Entities.Integrations;

/// <summary>
/// Pending: nothing is posted yet. Starting: a stream is being started and its message timestamp is not known yet. Streaming: the stream's
/// timestamp is known. Progress: the stream ended and the run continues in a progress message, whose timestamp is known; the answer
/// follows as a message. Stopped: the run ended and its stream, whose timestamp is known, is replaced by the stored answer.
/// </summary>
public enum SlackDeliveryState { Pending = 0, Starting = 1, Streaming = 2, Progress = 3, Stopped = 4 }

/// <summary>The agent session status a delivery last set.</summary>
public enum SlackSessionState { None = 0, Processing = 1, Suspended = 2, Active = 3 }

/// <summary>
/// How one <see cref="IntegrationDelivery"/> is carried in Slack: the requester as the stream's recipient, the stream or progress message
/// and their timestamps, the characters streamed, which Slack limits per stream, the answer messages posted, the session status last set
/// and the session title still to set. Written by the relay holding the delivery's lease; it holds no answer text.
/// </summary>
public sealed class SlackDelivery
{
    public Guid RunId { get; set; }
    public Guid TenantId { get; set; }
    public string RecipientUserId { get; set; } = "";
    public string RecipientTeamId { get; set; } = "";
    public SlackDeliveryState State { get; set; }
    public string? StreamTimestamp { get; set; }
    public DateTimeOffset? StreamStartedAt { get; set; }
    public int StreamedCharacters { get; set; }
    public string? ProgressTimestamp { get; set; }
    /// <summary>The messages of the answer posted so far, each committed before the next is posted.</summary>
    public int AnswerMessages { get; set; }
    public SlackSessionState SessionStatus { get; set; }
    public DateTimeOffset? SessionStatusAt { get; set; }
    /// <summary>
    /// The question, as the title of the agent session the delivery's first status creates; Slack keeps the title of the request that created
    /// the session. Cleared once that status is set.
    /// </summary>
    public string? Title { get; set; }
}

