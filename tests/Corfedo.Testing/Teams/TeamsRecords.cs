using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;

namespace Corfedo.Testing.Teams;

/// <summary>
/// One request as the fake received it, before processing: the operation it maps to (<see cref="TeamsOperations"/>), the HTTP
/// method, path and query, the bearer token or client credential, the body and the time it arrived.
/// </summary>
public sealed record TeamsApiCall
{
    public required string Operation { get; init; }
    public required string HttpMethod { get; init; }
    public required string Path { get; init; }
    public required string Query { get; init; }
    public string? BearerToken { get; init; }
    public required string Body { get; init; }
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>The body as JSON, or null when it is not a JSON object.</summary>
    public JsonObject? Json => TeamsFake.ParseObject(Body);
}

/// <summary>The operation names under which calls are recorded and faults are injected.</summary>
public static class TeamsOperations
{
    public const string SendActivity = "sendActivity", ReplyToActivity = "replyToActivity", SendReplyChainActivity = "sendReplyChainActivity",
        UpdateActivity = "updateActivity",
        DeleteActivity = "deleteActivity", CreateConversation = "createConversation", GetTeam = "getTeam",
        GetTeamChannels = "getTeamChannels", Token = "token", Authorize = "authorize", AdminConsent = "adminConsent",
        Metadata = "metadata";
}

/// <summary>A fault applied to the next call of an operation.</summary>
public abstract record TeamsFault
{
    private TeamsFault() { }

    /// <summary>HTTP 429 with <c>Retry-After</c> in whole seconds and the body Teams sends, <c>"API calls quota exceeded"</c>.</summary>
    public static TeamsFault Throttled(TimeSpan retryAfter) => new Throttle(retryAfter);
    /// <summary>A Bot Connector error, <c>{"error":{"code","message"}}</c> with the status, without processing the call.</summary>
    public static TeamsFault Error(int status, string code, string message) => new ErrorResponse(status, code, message);
    /// <summary>Waits before processing the call.</summary>
    public static TeamsFault Delay(TimeSpan delay) => new Delayed(delay);
    /// <summary>Processes the call, then aborts the connection without a response.</summary>
    public static TeamsFault DropResponse { get; } = new Dropped();

    internal sealed record Throttle(TimeSpan RetryAfter) : TeamsFault;
    internal sealed record ErrorResponse(int Status, string Code, string Message) : TeamsFault;
    internal sealed record Delayed(TimeSpan Duration) : TeamsFault;
    internal sealed record Dropped : TeamsFault;
}

/// <summary>
/// A bot's Entra application: its application (client) ID, which is also the bot ID, its home tenant, where its app token comes
/// from, and its credentials. The Bot Connector accepts only tokens of the home tenant.
/// </summary>
public sealed class TeamsBot
{
    internal readonly List<string> Secrets = [];
    internal readonly List<X509Certificate2> Certificates = [];
    internal readonly HashSet<string> ConsentedTenants = [];

    public required string AppId { get; init; }
    public required string HomeTenantId { get; init; }
    public string Name { get; init; } = "Corfedo";
    /// <summary>The bot's ID in conversations, <c>28:{AppId}</c>.</summary>
    public string BotId => "28:" + AppId;
}

/// <summary>A user of a tenant: the Teams user ID (<c>29:…</c>), the Entra object ID and the sign-in name.</summary>
public sealed record TeamsUser
{
    public required string Id { get; init; }
    public required string AadObjectId { get; init; }
    public required string TenantId { get; init; }
    public required string Name { get; init; }
    public required string UserPrincipalName { get; init; }
    /// <summary>Whether the user may grant tenant-wide admin consent.</summary>
    public bool IsAdmin { get; init; }
}

public enum TeamsConversationType { Personal, GroupChat, Channel }

/// <summary>
/// A conversation the Bot Connector knows: a personal chat, a group chat (also a Microsoft 365 Copilot conversation) or a team's
/// channel. A channel thread is addressed as <c>{channel ID};messageid={root ID}</c>; the channel itself as its ID. A personal chat also
/// has a chat ID (<c>19:{user}_{app}@unq.gbl.spaces</c>), which names it for its threads.
/// </summary>
public sealed class TeamsFakeConversation
{
    internal readonly HashSet<string> Members = [];
    internal readonly HashSet<string> Bots = [];
    // The top-level messages people wrote in a personal chat, which threads hang from, with whether Teams no longer has them.
    internal readonly Dictionary<string, bool> UserMessages = [];

    public required string Id { get; init; }
    /// <summary>A personal chat's chat ID, <c>channelData.chat.id</c> of its messages.</summary>
    public string? ChatId { get; init; }
    /// <summary>A personal chat whose threads Teams refuses, although its messages name their root (microsoft/teams-sdk#3086).</summary>
    public bool ThreadsRefused { get; set; }
    public required TeamsConversationType Type { get; init; }
    public required string TenantId { get; init; }
    public string? Name { get; init; }
    /// <summary>The team of a channel.</summary>
    public TeamsTeam? Team { get; init; }
    /// <summary>A Microsoft 365 Copilot conversation, which arrives as a group chat with <c>productContext: COPILOT</c>.</summary>
    public bool Copilot { get; init; }

    public IReadOnlyCollection<string> MemberIds => Members;
}

/// <summary>A team: its ID, which is also its General channel's ID, its name, its Microsoft 365 group and its channels.</summary>
public sealed class TeamsTeam
{
    internal readonly List<TeamsFakeConversation> ChannelList = [];

    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string AadGroupId { get; init; }
    public required string TenantId { get; init; }

    public IReadOnlyList<TeamsFakeConversation> Channels => ChannelList;
    public TeamsFakeConversation General => ChannelList[0];
    public TeamsFakeConversation Channel(string name) => ChannelList.Single(channel => channel.Name == name);
}

/// <summary>An activity the bot sent and the Bot Connector kept, with its latest content.</summary>
public sealed record TeamsSentActivity
{
    public required string Id { get; init; }
    public required string ConversationId { get; init; }
    /// <summary>The top-level message of the personal chat thread the activity was posted under; null at the top level.</summary>
    public string? ThreadRootId { get; init; }
    public required string BotAppId { get; init; }
    public required JsonObject Activity { get; init; }
    /// <summary>The recipient of a targeted activity, which only they see.</summary>
    public string? TargetedTo { get; init; }
    public required DateTimeOffset SentAt { get; init; }
    public int Updates { get; init; }
    public bool Deleted { get; init; }

    public string? Text => (string?)Activity["text"];
}

public enum TeamsStreamState { Open, Final, StoppedByUser }

/// <summary>
/// A stream: opened by its first <c>typing</c> activity, carried by later ones with its ID and an increasing sequence, ended by a
/// final message. <see cref="Text"/> is the content shown as streamed so far, <see cref="Informative"/> the latest informative update shown.
/// </summary>
public sealed record TeamsStream
{
    public required string Id { get; init; }
    public required string ConversationId { get; init; }
    public required string BotAppId { get; init; }
    public required DateTimeOffset OpenedAt { get; init; }
    public TeamsStreamState State { get; init; }
    public int LastSequence { get; init; }
    public string Text { get; init; } = "";
    public string? Informative { get; init; }
    public bool ContentStarted { get; init; }
    public int Requests { get; init; }
    /// <summary>Updates dropped because their sequence was not above the last accepted one.</summary>
    public int Dropped { get; init; }
    public JsonObject? Final { get; init; }
}

/// <summary>How the ingress driver signs an activity; the default is a valid Bot Connector token.</summary>
public sealed record TeamsSigning
{
    public static TeamsSigning Valid { get; } = new();

    /// <summary>Omits the <c>Authorization</c> header.</summary>
    public bool NoToken { get; init; }
    /// <summary>Moves the token's validity window: a negative offset beyond its lifetime and the clock skew makes it expired.</summary>
    public TimeSpan Offset { get; init; }
    /// <summary>Replaces the audience, which is the bot's application ID.</summary>
    public string? Audience { get; init; }
    /// <summary>Signs with a key that the Bot Framework metadata does not list.</summary>
    public bool UnknownKey { get; init; }
    /// <summary>Signs with a listed key whose endorsements do not include <c>msteams</c>.</summary>
    public bool UnendorsedKey { get; init; }
    /// <summary>Replaces the <c>serviceurl</c> claim, which matches the activity's <c>serviceUrl</c>.</summary>
    public string? ServiceUrl { get; init; }
}

/// <summary>One delivery attempt and its response; <see cref="StatusCode"/> is null when no response arrived.</summary>
public sealed record TeamsDeliveryAttempt(int Attempt, int? StatusCode, string? Body);

public sealed record TeamsDelivery(IReadOnlyList<TeamsDeliveryAttempt> Attempts)
{
    public TeamsDeliveryAttempt Last => Attempts[^1];
}
