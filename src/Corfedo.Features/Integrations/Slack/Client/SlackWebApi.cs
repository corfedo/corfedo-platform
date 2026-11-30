using System.Text.Json;
using SlackNet;
using SlackNet.Blocks;
using SlackNet.WebApi;
using Corfedo.Runtime.Scheduling;

namespace Corfedo.Features.Integrations.Slack.Client;

/// <summary>A Slack Web API call Slack refused (<see cref="ErrorCode"/> is Slack's code), rate limited, or that did not reach Slack.</summary>
public sealed class SlackCallFailure(string errorCode, string message, TimeSpan? retryAfter = null, Exception? inner = null) : Exception(message, inner), ITransientFailure
{
    public const string Unreachable = "unreachable", RateLimited = "ratelimited";

    public string ErrorCode { get; } = errorCode;
    public TimeSpan? RetryAfter { get; } = retryAfter;

    /// <summary>The call may succeed when repeated: Slack was unreachable, rate limited it, or reported a server-side error.</summary>
    public bool Transient => ErrorCode is Unreachable or RateLimited or "internal_error" or "fatal_error" or "service_unavailable" or "request_timeout";

    /// <summary>Slack no longer accepts the bot token of the call.</summary>
    public bool TokenRejected => ErrorCode is "token_revoked" or "invalid_auth" or "account_inactive" or "token_expired" or "not_authed";
}

/// <summary>The result of <c>oauth.v2.access</c> for a bot install.</summary>
public sealed record SlackInstallGrant
{
    public required string BotToken { get; init; }
    public required string AppId { get; init; }
    public required string BotUserId { get; init; }
    public required string TeamId { get; init; }
    public required string TeamName { get; init; }
    public required IReadOnlyList<string> Scopes { get; init; }
    public required bool EnterpriseInstall { get; init; }
}

/// <summary>The bot identity <c>auth.test</c> reports for a token.</summary>
public sealed record SlackBotIdentity
{
    public required string TeamId { get; init; }
    public required string UserId { get; init; }
}

/// <summary>The account Sign in with Slack authenticated, from the claims of the ID token.</summary>
public sealed record SlackSignInIdentity
{
    public required string UserId { get; init; }
    public required string TeamId { get; init; }
    public string? Name { get; init; }
}

/// <summary>
/// A button that opens <see cref="Url"/> in the browser. Slack also sends a <c>block_actions</c> interaction with <see cref="Action"/>, which
/// needs no processing.
/// </summary>
public sealed record SlackButton
{
    public const string Action = "open";

    public required string Text { get; init; }
    public required Uri Url { get; init; }
}

/// <summary>A channel of the bot's workspace as <c>conversations.list</c> returns it.</summary>
public sealed record SlackChannel
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required bool Private { get; init; }
    public required bool Member { get; init; }
}

/// <summary>A message the app posted: its channel and timestamp.</summary>
public sealed record SlackPostedMessage
{
    public required string Channel { get; init; }
    public required string Ts { get; init; }
}

public enum SlackTaskState { Pending, InProgress, Complete, Error }

/// <summary>One task of a streamed answer or of a progress message's plan: a tool call or subagent, by a stable ID.</summary>
public sealed record SlackTask
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required SlackTaskState State { get; init; }
    /// <summary>A note under the task, as plain text.</summary>
    public string? Details { get; init; }
}

/// <summary>What one stream call adds: Markdown text, then the title of the stream's plan when given, then task updates.</summary>
public sealed record SlackStreamContent
{
    public string Markdown { get; init; } = "";
    public string? PlanTitle { get; init; }
    public IReadOnlyList<SlackTask> Tasks { get; init; } = [];
    public bool IsEmpty => Markdown.Length == 0 && PlanTitle is null && Tasks.Count == 0;
}

/// <summary>
/// A cited source listed under an answer: its number, the text shown, the link that opens it and, for its citation card, the repository, the
/// path and the lines it points to.
/// </summary>
public sealed record SlackSource
{
    public required int Index { get; init; }
    public required string Text { get; init; }
    public required string Url { get; init; }
    public required string Repository { get; init; }
    public string? Path { get; init; }
    public string? Lines { get; init; }
}

public enum SlackSessionStatus { Active, Processing, Suspended }

public sealed record SlackSuggestedPrompt
{
    public required string Title { get; init; }
    public required string Message { get; init; }
}

/// <summary>
/// The Slack Web API methods Corfedo calls, through SlackNet. Rate limits are never retried inside a call: a 429 is a
/// <see cref="SlackCallFailure"/> with Slack's <c>Retry-After</c>, so callers keep control of their backoff. Every call names its token
/// explicitly, so a call made after a token change uses the new token.
/// </summary>
public sealed class SlackWebApi(HttpClient http)
{
    public const string Issuer = "https://slack.com";
    private static readonly SlackJsonSettings Json = Default.JsonSettings();
    private readonly SlackApiClient _client = new(Default.Http(Json, () => http), Default.UrlBuilder(Json), Json, NoToken.Instance, NoToken.Instance)
    {
        DisableRetryOnRateLimit = true
    };

    /// <summary>Exchanges a bot install code (<c>oauth.v2.access</c>); the client credentials are sent as arguments, without a bearer
    /// token.</summary>
    public Task<SlackInstallGrant> ExchangeInstallCodeAsync(string clientId, string clientSecret, string code, string redirectUri,
        CancellationToken cancellationToken) => CallAsync(async () =>
    {
        var response = await _client.OAuthV2.Access(clientId, clientSecret, code, null, redirectUri, null, cancellationToken: cancellationToken);
        return new SlackInstallGrant
        {
            BotToken = response.AccessToken ?? "", AppId = response.AppId ?? "", BotUserId = response.BotUserId ?? "", TeamId = response.Team?.Id ?? "",
            TeamName = response.Team?.Name ?? "", EnterpriseInstall = response.IsEnterpriseInstall,
            Scopes = (response.Scope ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        };
    });

    /// <summary>The team and bot user of a bot token (<c>auth.test</c>).</summary>
    public Task<SlackBotIdentity> AuthTestAsync(string botToken, CancellationToken cancellationToken) => CallAsync(async () =>
    {
        var response = await _client.WithAccessToken(botToken).Auth.Test(cancellationToken);
        return new SlackBotIdentity { TeamId = response.TeamId ?? "", UserId = response.UserId ?? "" };
    });

    /// <summary>
    /// The name Slack shows for a user (<c>users.info</c>): the display name, or the full name when none is set, or the username, which every
    /// user has.
    /// </summary>
    public Task<string> UserNameAsync(string botToken, string user, CancellationToken cancellationToken) => CallAsync(async () =>
    {
        var found = await _client.WithAccessToken(botToken).Users.Info(user, cancellationToken: cancellationToken);
        return new[] { found.Profile?.DisplayName, found.Profile?.RealName, found.RealName, found.Name }.First(x => !string.IsNullOrWhiteSpace(x))!.Trim();
    });

    /// <summary>
    /// The workspace's public channels and the private channels the bot is in, archived ones excluded (<c>conversations.list</c>, bot scopes
    /// <c>channels:read</c> and <c>groups:read</c>), page by page until the end or until more than <paramref name="maximum"/> are read;
    /// <c>Truncated</c> says the list stopped there.
    /// </summary>
    public async Task<(IReadOnlyList<SlackChannel> Channels, bool Truncated)> ChannelsAsync(string botToken, int maximum, CancellationToken cancellationToken)
    {
        List<SlackChannel> channels = [];
        string? cursor = null;
        do
        {
            var page = await CallAsync(() => _client.WithAccessToken(botToken).Conversations.List(true, 1000,
                [ConversationType.PublicChannel, ConversationType.PrivateChannel], cursor, cancellationToken: cancellationToken));
            channels.AddRange(page.Channels.Select(x => new SlackChannel
            {
                Id = x.Id, Name = x.Name, Private = x.IsPrivate, Member = x.IsMember
            }));
            cursor = page.ResponseMetadata?.NextCursor;
        } while (!string.IsNullOrEmpty(cursor) && channels.Count <= maximum);
        return channels.Count > maximum ? (channels[..maximum], true) : (channels, false);
    }

    /// <summary>
    /// Exchanges a Sign in with Slack code with its PKCE verifier (<c>openid.connect.token</c>), sent as a form body through SlackNet's generic
    /// <c>Post</c> because its wrapped method sends no verifier. The ID token arrives directly from Slack over TLS, so its issuer, audience and
    /// expiry are checked without verifying its signature (OpenID Connect Core 3.1.3.7).
    /// </summary>
    public Task<SlackSignInIdentity> ExchangeSignInCodeAsync(string clientId, string clientSecret, string code, string codeVerifier, string redirectUri,
        DateTimeOffset now, CancellationToken cancellationToken) => CallAsync(async () =>
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId, ["client_secret"] = clientSecret, ["code"] = code, ["grant_type"] = "authorization_code",
            ["redirect_uri"] = redirectUri, ["code_verifier"] = codeVerifier
        });
        var response = await _client.Post<OpenIdToken>("openid.connect.token", [], form, cancellationToken);
        return Claims(response?.IdToken, clientId, now);
    });

    /// <summary>Posts a notice only the user sees in a channel or thread (<c>chat.postEphemeral</c>), with a button when given.</summary>
    public Task PostEphemeralAsync(string botToken, string channel, string user, string text, string? threadTs, CancellationToken cancellationToken,
        SlackButton? button = null) =>
        CallAsync(() => _client.WithAccessToken(botToken).Chat.PostEphemeral(user, new Message
        {
            Channel = channel, ThreadTs = threadTs, Text = Fallback(text, button), Blocks = Notice(text, button)
        }, cancellationToken));

    /// <summary>
    /// Posts a notice with a button when given (<c>chat.postMessage</c>), in a thread when given; a user ID as the channel posts in the app's
    /// direct message with that user.
    /// </summary>
    public Task<SlackPostedMessage> PostNoticeAsync(string botToken, string channel, string? threadTs, string text, SlackButton? button,
        CancellationToken cancellationToken) => CallAsync(async () =>
    {
        var posted = await _client.WithAccessToken(botToken).Chat.PostMessage(new Message
        {
            Channel = channel, ThreadTs = threadTs, Text = Fallback(text, button), Blocks = Notice(text, button)
        }, cancellationToken);
        return new SlackPostedMessage { Channel = posted.Channel, Ts = posted.Ts };
    });

    /// <summary>Replaces a notice the app posted (<c>chat.update</c>), with a button when given.</summary>
    public Task UpdateNoticeAsync(string botToken, string channel, string ts, string text, SlackButton? button, CancellationToken cancellationToken) =>
        CallAsync(() => _client.WithAccessToken(botToken).Chat.Update(new MessageUpdate
        {
            ChannelId = channel, Ts = ts, Text = Fallback(text, button), Blocks = Notice(text, button)
        }, cancellationToken));

    /// <summary>
    /// Posts a message in a thread (<c>chat.postMessage</c>): a plan block of tasks when given, then Markdown as one <c>markdown</c> block, then
    /// the sources when given. Returns the message's timestamp.
    /// </summary>
    public Task<string> PostMessageAsync(string botToken, string channel, string threadTs, string markdown, string? planTitle,
        IReadOnlyList<SlackTask> plan, CancellationToken cancellationToken, IReadOnlyList<SlackSource>? sources = null) => CallAsync(async () =>
        (await _client.WithAccessToken(botToken).Chat.PostMessage(new Message
        {
            Channel = channel, ThreadTs = threadTs, Text = Notification(markdown, planTitle),
            Blocks = [.. Blocks(markdown, planTitle, plan), .. Sources(sources ?? [])]
        }, cancellationToken)).Ts);

    /// <summary>
    /// Replaces the content of a message the app posted, or of a stream it stopped (<c>chat.update</c>): a plan block of tasks when given, then
    /// the Markdown, then the sources when given.
    /// </summary>
    public Task UpdateMessageAsync(string botToken, string channel, string ts, string markdown, string? planTitle, IReadOnlyList<SlackTask> plan,
        CancellationToken cancellationToken, IReadOnlyList<SlackSource>? sources = null) => CallAsync(() => _client.WithAccessToken(botToken).Chat.Update(new MessageUpdate
        {
            ChannelId = channel, Ts = ts, Text = Notification(markdown, planTitle), Blocks = [.. Blocks(markdown, planTitle, plan), .. Sources(sources ?? [])]
        }, cancellationToken));

    /// <summary>
    /// Starts a streamed reply in a thread (<c>chat.startStream</c>) with its first content; the recipient is required outside direct
    /// messages. Its tasks show together in one plan, apart from the text. Returns the stream's message timestamp.
    /// </summary>
    public Task<string> StartStreamAsync(string botToken, string channel, string threadTs, string recipientUserId, string recipientTeamId,
        SlackStreamContent content, CancellationToken cancellationToken) => CallAsync(async () =>
        (await _client.WithAccessToken(botToken).Chat.StartStream(channel, threadTs, recipientUserId: recipientUserId, recipientTeamId: recipientTeamId,
            chunks: Chunks(content), taskDisplayMode: TaskDisplayMode.Plan, cancellationToken: cancellationToken)).Ts);

    /// <summary>Appends text and task updates to a stream (<c>chat.appendStream</c>). A call that does not return may have been applied.</summary>
    public Task AppendStreamAsync(string botToken, string channel, string ts, SlackStreamContent content, CancellationToken cancellationToken) =>
        CallAsync(() => _client.WithAccessToken(botToken).Chat.AppendStream(channel, ts, chunks: Chunks(content), cancellationToken: cancellationToken));

    /// <summary>
    /// Stops a stream (<c>chat.stopStream</c>) with its last content, the sources shown below the finished message when given, and sets the
    /// session to <paramref name="status"/>.
    /// </summary>
    public Task StopStreamAsync(string botToken, string channel, string ts, SlackStreamContent content, SlackSessionStatus status,
        CancellationToken cancellationToken, IReadOnlyList<SlackSource>? sources = null) => CallAsync(() => _client.WithAccessToken(botToken).Chat.StopStream(
        channel, ts, blocks: sources is { Count: > 0 } ? Sources(sources) : null, chunks: content.IsEmpty ? null : Chunks(content), sessionStatus: Status(status),
        cancellationToken: cancellationToken));

    /// <summary>
    /// Uploads a file into a thread (<c>files.getUploadURLExternal</c>, the upload URL, then <c>files.completeUploadExternal</c>). Returns the
    /// file's ID.
    /// </summary>
    public Task<string> UploadFileAsync(string botToken, string channel, string threadTs, string fileName, string title, byte[] content,
        CancellationToken cancellationToken) => CallAsync(async () =>
        (await _client.WithAccessToken(botToken).Files.Upload(new FileUpload(fileName, content) { Title = title }, channel, threadTs,
            cancellationToken: cancellationToken)).Id);

    /// <summary>
    /// Sets the status of a thread's agent session (<c>agents.sessions.setStatus</c>); the title and initiator apply only when the call
    /// creates the session.
    /// </summary>
    public Task SetSessionStatusAsync(string botToken, string channel, string threadTs, SlackSessionStatus status, string? title, string? initiatorUserId,
        CancellationToken cancellationToken) => CallAsync(() => _client.WithAccessToken(botToken).AgentsSessions.SetStatus(channel, threadTs, Status(status),
        title: title, initiatorUserId: initiatorUserId, cancellationToken: cancellationToken));

    /// <summary>
    /// Sets the prompts at the top of the agent's Messages tab (<c>assistant.threads.setSuggestedPrompts</c>). Agent apps send no
    /// <c>thread_ts</c>; Slack ignores such a call without an error.
    /// </summary>
    public Task SetSuggestedPromptsAsync(string botToken, string channel, string? title, IReadOnlyList<SlackSuggestedPrompt> prompts,
        CancellationToken cancellationToken) => CallAsync(() => _client.WithAccessToken(botToken).AssistantThreads.SetSuggestedPrompts(channel,
        [.. prompts.Select(x => new AssistantPrompt { Title = x.Title, Message = x.Message })], title, cancellationToken));

    // The notification text of a message with blocks: its first line, or the plan's title.
    private static string Notification(string markdown, string? planTitle)
    {
        var line = markdown.Split('\n', 2)[0].Trim();
        var text = line.Length > 0 ? line : planTitle ?? "";
        return text.Length <= 150 ? text : text[..150];
    }

    // A notice's text, and the button's link for notifications and clients that show no blocks.
    private static string Fallback(string text, SlackButton? button) => button is null ? text : $"{text} <{button.Url.AbsoluteUri}|{button.Text}>";

    private static List<Block> Notice(string text, SlackButton? button) => button is null ? [new MarkdownBlock { Text = text }] :
    [
        new MarkdownBlock { Text = text },
        new ActionsBlock
        {
            Elements = [new SlackNet.Blocks.Button { Text = button.Text, Url = button.Url.AbsoluteUri, ActionId = SlackButton.Action, Style = ButtonStyle.Primary }]
        }
    ];

    private static RichTextBlock? Plain(string? text) =>
        text is null ? null : new RichTextBlock { Elements = [new RichTextSection { Elements = [new RichTextText { Text = text }] }] };

    private static List<Block> Blocks(string markdown, string? planTitle, IReadOnlyList<SlackTask> plan)
    {
        List<Block> blocks = [];
        if (plan.Count > 0)
            blocks.Add(new PlanBlock
            {
                Title = planTitle ?? "",
                Tasks = [.. plan.Select(x => new TaskCardBlock { TaskId = x.Id, Title = x.Title, Status = Card(x.State), Details = Plain(x.Details) })]
            });
        if (markdown.Length > 0) blocks.Add(new MarkdownBlock { Text = markdown });
        return blocks;
    }

    // The sources under an answer: a heading, then one citation per line.
    private static List<Block> Sources(IReadOnlyList<SlackSource> sources) => sources.Count == 0 ? [] :
    [
        new RichTextBlock
        {
            Elements =
            [
                new RichTextSection { Elements = [new RichTextText { Text = "Sources", Style = new() { Bold = true } }] },
                new RichTextList
                {
                    Style = RichTextListStyle.Bullet,
                    Elements = [.. sources.Select(x => new RichTextSection { Elements = [new SlackCitation
                    {
                        Url = x.Url, Text = x.Text, Index = x.Index,
                        Details = new() { DisplayName = x.Repository, Title = x.Path ?? x.Repository, Snippet = x.Lines ?? "" }
                    }] })]
                }
            ]
        }
    ];

    private static List<StreamChunk> Chunks(SlackStreamContent content)
    {
        List<StreamChunk> chunks = [];
        if (content.Markdown.Length > 0) chunks.Add(new MarkdownTextChunk { Text = content.Markdown });
        if (content.PlanTitle is { } title) chunks.Add(new PlanUpdateChunk { Title = title });
        chunks.AddRange(content.Tasks.Select(x => new TaskUpdateChunk { Id = x.Id, Title = x.Title, Status = Card(x.State), Details = x.Details }));
        return chunks;
    }

    private static TaskCardStatus Card(SlackTaskState state) => state switch
    {
        SlackTaskState.Pending => TaskCardStatus.Pending,
        SlackTaskState.InProgress => TaskCardStatus.InProgress,
        SlackTaskState.Complete => TaskCardStatus.Complete,
        _ => TaskCardStatus.Error
    };

    private static AgentSessionStatus Status(SlackSessionStatus status) => status switch
    {
        SlackSessionStatus.Processing => AgentSessionStatus.Processing,
        SlackSessionStatus.Suspended => AgentSessionStatus.Suspended,
        _ => AgentSessionStatus.Active
    };

    private static SlackSignInIdentity Claims(string? idToken, string clientId, DateTimeOffset now)
    {
        var parts = idToken?.Split('.') ?? [];
        if (parts.Length != 3) throw new SlackCallFailure("invalid_id_token", "Slack returned no ID token.");
        try
        {
            using var claims = JsonDocument.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(parts[1]));
            var root = claims.RootElement;
            string? Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var audience = root.TryGetProperty("aud", out var aud) && (aud.ValueKind == JsonValueKind.String ? aud.GetString() == clientId
                : aud.ValueKind == JsonValueKind.Array && aud.EnumerateArray().Any(x => x.GetString() == clientId));
            var expires = root.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : DateTimeOffset.MinValue;
            if (Text("iss") != Issuer || !audience || expires <= now || Text("https://slack.com/user_id") is not { Length: > 0 } user
                || Text("https://slack.com/team_id") is not { Length: > 0 } team)
                throw new SlackCallFailure("invalid_id_token", "Slack's ID token is not valid for this client.");
            return new SlackSignInIdentity { UserId = user, TeamId = team, Name = Text("name") };
        }
        catch (Exception error) when (error is JsonException or FormatException)
        {
            throw new SlackCallFailure("invalid_id_token", "Slack's ID token could not be read.", inner: error);
        }
    }

    private static async Task<T> CallAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (SlackRateLimitException error)
        {
            throw new SlackCallFailure(SlackCallFailure.RateLimited, "Slack rate limited the call.", error.RetryAfter, error);
        }
        catch (SlackException error)
        {
            throw new SlackCallFailure(error.ErrorCode ?? "error", "Slack refused the call.", inner: error);
        }
        catch (HttpRequestException error)
        {
            throw new SlackCallFailure(SlackCallFailure.Unreachable, "Slack could not be reached.", inner: error);
        }
        catch (OperationCanceledException error) when (error.InnerException is TimeoutException)
        {
            throw new SlackCallFailure(SlackCallFailure.Unreachable, "Slack did not answer in time.", inner: error);
        }
        catch (Exception error) when (error is Newtonsoft.Json.JsonException or IOException)
        {
            throw new SlackCallFailure(SlackCallFailure.Unreachable, "Slack's response could not be read.", inner: error);
        }
    }

    private static async Task CallAsync(Func<Task> call) => await CallAsync(async () => { await call(); return true; });

    /// <summary>
    /// The <c>citation</c> rich text element (https://docs.slack.dev/reference/block-kit/block-elements/citation-element), which SlackNet
    /// does not model; its <c>web</c> details name the repository, the path and the lines.
    /// </summary>
    private sealed class SlackCitation() : RichTextSectionElement("citation")
    {
        public string Url { get; set; } = "";
        public string Text { get; set; } = "";
        public int Index { get; set; }
        public CitationDetails Details { get; set; } = new();
    }

    private sealed class CitationDetails
    {
        public string CitationType { get; set; } = "web";
        public string DisplayName { get; set; } = "";
        public string Title { get; set; } = "";
        public string Snippet { get; set; } = "";
    }

    private sealed class OpenIdToken
    {
        public string? IdToken { get; set; }
    }

    private sealed class NoToken : ISlackApiTokenProvider, ISlackAppLevelTokenProvider
    {
        public static readonly NoToken Instance = new();
        public Task<string> GetApiToken(SlackApiCallContext context, CancellationToken cancellationToken) => Task.FromResult("");
        public Task<string> GetAppLevelToken(SlackApiCallContext context, CancellationToken cancellationToken) => Task.FromResult("");
    }
}

/// <summary>The HTTP settings of Slack's Web API calls, the Socket Mode connector's included: redirects are not followed.</summary>
public static class SlackHttp
{
    /// <summary>The bound of each call.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static SocketsHttpHandler Handler() => new()
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };
}
