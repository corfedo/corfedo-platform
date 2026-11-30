using System.Text.Json.Nodes;

namespace Corfedo.Testing.Slack;

/// <summary>
/// One Web API call or upload as the fake received it. <see cref="Arguments"/> merges query, form and JSON arguments;
/// form values stay strings, as Slack receives them. <see cref="ReceivedAt"/> is when the fake received it.
/// </summary>
public sealed record SlackApiCall(string Method, string HttpMethod, string? Token, string? ContentType, JsonObject Arguments, string Body)
{
    public DateTimeOffset ReceivedAt { get; init; } = DateTimeOffset.UtcNow;

    public string? Argument(string name) => SlackFake.Text(Arguments, name);
}

/// <summary>A fault applied to the next call of a method.</summary>
public abstract record SlackFault
{
    private SlackFault() { }

    /// <summary>HTTP 429 with <c>Retry-After</c> in whole seconds, as Slack's rate limiter answers.</summary>
    public static SlackFault RateLimited(TimeSpan retryAfter) => new RateLimit(retryAfter);
    /// <summary><c>{"ok":false,"error":code}</c> with HTTP 200, without processing the call.</summary>
    public static SlackFault Error(string code) => new ErrorCode(code);
    /// <summary>Waits before processing the call.</summary>
    public static SlackFault Delay(TimeSpan delay) => new Delayed(delay);
    /// <summary>Processes the call, then aborts the connection without a response.</summary>
    public static SlackFault DropResponse { get; } = new Dropped();

    internal sealed record RateLimit(TimeSpan RetryAfter) : SlackFault;
    internal sealed record ErrorCode(string Code) : SlackFault;
    internal sealed record Delayed(TimeSpan Duration) : SlackFault;
    internal sealed record Dropped : SlackFault;
}

/// <summary>A bot token of one installation: the app, the workspace and the app's bot user in it.</summary>
public sealed record SlackBotToken(string Token, string AppId, string TeamId, string BotUserId, string BotId, string TeamName = "Test workspace");

/// <summary>An app's OAuth client, used by <c>oauth.v2.access</c>.</summary>
public sealed record SlackOAuthClient(string AppId, string ClientId, string ClientSecret);

/// <summary>
/// An authorization code that one successful <c>oauth.v2.access</c> exchanges for <see cref="Bot"/>. A non-null
/// <see cref="RedirectUri"/> or <see cref="CodeVerifier"/> must be repeated in the exchange.
/// </summary>
public sealed record SlackInstallGrant(string Code, string ClientId, SlackBotToken Bot, string Scope, string AuthedUserId,
    string? RedirectUri = null, string? CodeVerifier = null, string? EnterpriseId = null, bool IsEnterpriseInstall = false);

/// <summary>
/// A Sign in with Slack authorization code that one <c>openid.connect.token</c> exchanges for an ID token of <see cref="UserId"/> in
/// <see cref="TeamId"/>. A non-null <see cref="RedirectUri"/> or <see cref="CodeVerifier"/> must be repeated in the exchange.
/// </summary>
public sealed record SlackSignInGrant
{
    public required string Code { get; init; }
    public required string ClientId { get; init; }
    public required string UserId { get; init; }
    public required string TeamId { get; init; }
    public string? Name { get; init; }
    public string? RedirectUri { get; init; }
    public string? CodeVerifier { get; init; }
    /// <summary>How long the ID token is valid; a negative lifetime issues an expired one.</summary>
    public TimeSpan IdTokenLifetime { get; init; } = TimeSpan.FromHours(1);
}

/// <summary>A workspace user as <c>users.info</c> returns them: the username, the full name and the display name, if set.</summary>
public sealed record SlackUser(string Id, string Name, string RealName, string? DisplayName = null);

/// <summary>A channel of the fake's workspace; <see cref="Member"/> says whether the app is in it.</summary>
public sealed record SlackChannelEntry(string Id, string Name, bool Private = false, bool Member = true, bool Archived = false, bool ExternallyShared = false);

/// <summary>A posted message as it now reads; <see cref="Updates"/> counts the <c>chat.update</c> calls that replaced its content.</summary>
public sealed record SlackMessage(string Channel, string Ts, string? ThreadTs, string AppId, string? Text, string? MarkdownText, JsonNode? Blocks, int Updates = 0);

/// <summary>A message only <see cref="User"/> sees; Slack keeps no record of it after delivery.</summary>
public sealed record SlackEphemeral(string Channel, string User, string Ts, string? ThreadTs, string AppId, string? Text, JsonNode? Blocks);

/// <summary>
/// A streaming message. <see cref="Text"/> is the accumulated Markdown, from <c>markdown_text</c> or
/// <c>markdown_text</c> chunks; <see cref="Chunks"/> holds every chunk in order; <see cref="StopBlocks"/> are the blocks shown below
/// the finished message; <see cref="TaskDisplayMode"/> is <c>timeline</c> or <c>plan</c>.
/// </summary>
public sealed record SlackStream(string Channel, string Ts, string ThreadTs, string AppId, string? RecipientUserId, string? RecipientTeamId,
    string? Mode, string Text, IReadOnlyList<JsonNode> Chunks, int Appends, SlackStreamState State, JsonNode? StopBlocks)
{
    public string TaskDisplayMode { get; init; } = "timeline";
}

public enum SlackStreamState { Streaming, Stopped, StoppedByUser }

public sealed record SlackSession(string ChannelId, string ThreadTs, string Status, string? Title, string? InitiatorUserId);

public sealed record SlackSuggestedPrompts(string ChannelId, string? ThreadTs, string? Title, JsonArray Prompts);

/// <summary>An external upload: requested, uploaded (with <see cref="Content"/>) and completed into a channel or thread.</summary>
public sealed record SlackFile(string Id, string FileName, int Length, string? AltText, string? SnippetType, byte[]? Content,
    bool Completed, string? Title, string? ChannelId, string? ThreadTs, string? InitialComment);
