using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Corfedo.Testing.Slack;

// Web API methods. Each handler names its reference page on docs.slack.dev; README.md lists them with the fake's limits.
public sealed partial class SlackFake
{
    private const int StreamTextLimit = 12_000, MarkdownBlockLimit = 12_000;
    private static readonly string[] SessionStatuses = ["active", "processing", "suspended", "closed"];

    private readonly Dictionary<string, SlackBotToken> _botTokens = [];
    private readonly Dictionary<string, string> _appTokens = [];
    private readonly HashSet<string> _revokedTokens = [];
    private readonly Dictionary<string, SlackOAuthClient> _oauthClients = [];
    private readonly Dictionary<string, SlackInstallGrant> _grants = [];
    private readonly Dictionary<string, SlackSignInGrant> _signIns = [];
    private readonly System.Security.Cryptography.RSA _idTokenKey = System.Security.Cryptography.RSA.Create(2048);
    private readonly Dictionary<string, SlackUser> _users = [];
    private readonly List<SlackChannelEntry> _channels = [];
    private readonly HashSet<(string Token, string Scope)> _withheldScopes = [];
    private readonly List<SlackMessage> _messages = [];
    private readonly List<SlackEphemeral> _ephemerals = [];
    private readonly Dictionary<(string Channel, string Ts), SlackStream> _streams = [];
    private readonly Dictionary<(string Channel, string ThreadTs), SlackSession> _sessions = [];
    private readonly List<SlackSuggestedPrompts> _prompts = [];
    private readonly Dictionary<string, SlackFile> _files = [];
    private long _sequence;

    public void AddBotToken(SlackBotToken token) { lock (_gate) _botTokens[token.Token] = token; }
    /// <summary>Registers an app-level token (<c>connections:write</c>) of <paramref name="appId"/>.</summary>
    public void AddAppToken(string token, string appId) { lock (_gate) _appTokens[token] = appId; }
    /// <summary>Later calls with the token fail with <c>token_revoked</c>.</summary>
    public void RevokeToken(string token) { lock (_gate) _revokedTokens.Add(token); }
    public void AddOAuthClient(SlackOAuthClient client) { lock (_gate) _oauthClients[client.ClientId] = client; }
    public void AddInstallGrant(SlackInstallGrant grant) { lock (_gate) _grants[grant.Code] = grant; }
    public void AddSignInGrant(SlackSignInGrant grant) { lock (_gate) _signIns[grant.Code] = grant; }
    /// <summary>A user that <c>users.info</c> finds.</summary>
    public void AddUser(SlackUser user) { lock (_gate) _users[user.Id] = user; }
    /// <summary>A channel that <c>conversations.list</c> returns, in the order added.</summary>
    public void AddChannel(SlackChannelEntry channel) { lock (_gate) _channels.Add(channel); }
    /// <summary>Calls that need <paramref name="scope"/> with <paramref name="token"/> fail with <c>missing_scope</c>.</summary>
    public void WithholdScope(string token, string scope) { lock (_gate) _withheldScopes.Add((token, scope)); }

    /// <summary>Marks a stream as stopped from Slack's UI; appends then fail with <c>stopped_by_user</c>.</summary>
    public void StopStreamByUser(string channel, string ts)
    {
        lock (_gate) _streams[(channel, ts)] = _streams[(channel, ts)] with { State = SlackStreamState.StoppedByUser };
        Changed();
    }

    public IReadOnlyList<SlackMessage> Messages { get { lock (_gate) return [.. _messages]; } }
    public IReadOnlyList<SlackEphemeral> Ephemerals { get { lock (_gate) return [.. _ephemerals]; } }
    public IReadOnlyList<SlackStream> Streams { get { lock (_gate) return [.. _streams.Values]; } }
    public SlackSession? FindSession(string channelId, string threadTs) { lock (_gate) return _sessions.GetValueOrDefault((channelId, threadTs)); }
    public IReadOnlyList<SlackSuggestedPrompts> SuggestedPrompts { get { lock (_gate) return [.. _prompts]; } }
    public IReadOnlyList<SlackFile> Files { get { lock (_gate) return [.. _files.Values]; } }

    internal static string? Text(JsonObject arguments, string name) => arguments[name] switch
    {
        null => null,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        var node => node.ToJsonString()
    };

    private async Task HandleApiAsync(HttpContext context)
    {
        var request = context.Request;
        var method = (string)request.RouteValues["method"]!;
        string body;
        using (var reader = new StreamReader(request.Body, Encoding.UTF8)) body = await reader.ReadToEndAsync(context.RequestAborted);
        var arguments = Arguments(request, body);
        var bearer = AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var header) && header.Scheme == "Bearer" ? header.Parameter : null;
        // apps.connections.open accepts the app-level token only in the Authorization header.
        var token = bearer ?? (method == "apps.connections.open" ? null : Text(arguments, "token"));
        var fault = Record(new SlackApiCall(method, request.Method, token, request.ContentType, arguments, body));
        if (await ApplyFaultAsync(context, fault)) return;
        JsonObject response;
        try { response = Invoke(method, arguments, token, request); }
        catch (SlackApiError error) { response = Failure(error.Code); }
        Changed();
        if (fault is SlackFault.Dropped) { context.Abort(); return; }
        await context.Response.WriteAsJsonAsync(response, context.RequestAborted);
    }

    // Rate-limited responses carry Retry-After in seconds (https://docs.slack.dev/apis/web-api/rate-limits#headers).
    private static async Task<bool> ApplyFaultAsync(HttpContext context, SlackFault? fault)
    {
        switch (fault)
        {
            case SlackFault.RateLimit limit:
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.RetryAfter = ((int)Math.Ceiling(limit.RetryAfter.TotalSeconds)).ToString();
                await context.Response.WriteAsJsonAsync(Failure("ratelimited"), context.RequestAborted);
                return true;
            case SlackFault.ErrorCode error:
                await context.Response.WriteAsJsonAsync(Failure(error.Code), context.RequestAborted);
                return true;
            case SlackFault.Delayed delayed:
                await Task.Delay(delayed.Duration, context.RequestAborted);
                return false;
            default:
                return false;
        }
    }

    // Arguments arrive in the query string, a form body or a JSON body (https://docs.slack.dev/apis/web-api#basics).
    private static JsonObject Arguments(HttpRequest request, string body)
    {
        var arguments = new JsonObject();
        foreach (var (name, value) in request.Query) arguments[name] = value.ToString();
        var mediaType = MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ? type.MediaType : null;
        if (mediaType == "application/json" && body.Length > 0 && JsonNode.Parse(body) is JsonObject json)
            foreach (var (name, value) in json) arguments[name] = value?.DeepClone();
        else if (mediaType == "application/x-www-form-urlencoded")
            foreach (var (name, value) in QueryHelpers.ParseQuery(body)) arguments[name] = value.ToString();
        return arguments;
    }

    private JsonObject Invoke(string method, JsonObject arguments, string? token, HttpRequest request)
    {
        lock (_gate)
        {
            return method switch
            {
                "oauth.v2.access" => OAuthAccess(arguments, request),
                "openid.connect.token" => OpenIdToken(arguments, request),
                "auth.test" => AuthTest(Bot(token)),
                "apps.connections.open" => ConnectionsOpen(token),
                "users.info" => UserInfo(Bot(token), arguments),
                "conversations.list" => ConversationsList(Bot(token), token!, arguments),
                "chat.postMessage" => PostMessage(Bot(token), arguments),
                "chat.postEphemeral" => PostEphemeral(Bot(token), arguments),
                "chat.update" => UpdateMessage(Bot(token), arguments),
                "chat.startStream" => StartStream(Bot(token), arguments),
                "chat.appendStream" => AppendStream(Bot(token), arguments),
                "chat.stopStream" => StopStream(Bot(token), arguments),
                "agents.sessions.setStatus" => SetSessionStatus(Bot(token), arguments),
                "assistant.threads.setSuggestedPrompts" => SetSuggestedPrompts(Bot(token), arguments),
                "files.getUploadURLExternal" => GetUploadUrl(Bot(token), arguments),
                "files.completeUploadExternal" => CompleteUpload(Bot(token), arguments),
                _ => throw new SlackApiError("unknown_method")
            };
        }
    }

    private SlackBotToken Bot(string? token)
    {
        if (token is null) throw new SlackApiError("not_authed");
        if (_revokedTokens.Contains(token)) throw new SlackApiError("token_revoked");
        if (_appTokens.ContainsKey(token)) throw new SlackApiError("not_allowed_token_type");
        return _botTokens.GetValueOrDefault(token) ?? throw new SlackApiError("invalid_auth");
    }

    // https://docs.slack.dev/reference/methods/oauth.v2.access — client credentials by HTTP Basic or as arguments.
    private JsonObject OAuthAccess(JsonObject arguments, HttpRequest request)
    {
        var (clientId, client) = Client(arguments, request);
        var code = Text(arguments, "code");
        if (code is null || !_grants.TryGetValue(code, out var grant) || grant.ClientId != clientId) throw new SlackApiError("invalid_code");
        if (grant.RedirectUri is not null && Text(arguments, "redirect_uri") != grant.RedirectUri) throw new SlackApiError("bad_redirect_uri");
        if (grant.CodeVerifier is not null && Text(arguments, "code_verifier") != grant.CodeVerifier) throw new SlackApiError("invalid_code_verifier");
        _grants.Remove(code);
        _botTokens[grant.Bot.Token] = grant.Bot;
        return Success(new JsonObject
        {
            ["access_token"] = grant.Bot.Token, ["token_type"] = "bot", ["scope"] = grant.Scope, ["bot_user_id"] = grant.Bot.BotUserId,
            ["app_id"] = client.AppId, ["team"] = new JsonObject { ["name"] = grant.Bot.TeamName, ["id"] = grant.Bot.TeamId },
            ["enterprise"] = grant.EnterpriseId is null ? null : new JsonObject { ["name"] = "Test enterprise", ["id"] = grant.EnterpriseId },
            ["authed_user"] = new JsonObject { ["id"] = grant.AuthedUserId }, ["is_enterprise_install"] = grant.IsEnterpriseInstall
        });
    }

    // https://docs.slack.dev/reference/methods/openid.connect.token — Sign in with Slack: the code and its PKCE verifier for an ID token
    // (https://docs.slack.dev/authentication/sign-in-with-slack#response) signed with the fake's own RS256 key.
    private JsonObject OpenIdToken(JsonObject arguments, HttpRequest request)
    {
        var (clientId, _) = Client(arguments, request);
        var code = Text(arguments, "code");
        if (code is null || !_signIns.TryGetValue(code, out var grant) || grant.ClientId != clientId) throw new SlackApiError("invalid_code");
        if (grant.RedirectUri is not null && Text(arguments, "redirect_uri") != grant.RedirectUri) throw new SlackApiError("bad_redirect_uri");
        if (grant.CodeVerifier is not null && Text(arguments, "code_verifier") != grant.CodeVerifier) throw new SlackApiError("invalid_code_verifier");
        _signIns.Remove(code);
        var now = DateTimeOffset.UtcNow;
        var claims = new JsonObject
        {
            ["iss"] = "https://slack.com", ["sub"] = grant.UserId, ["aud"] = clientId, ["exp"] = (now + grant.IdTokenLifetime).ToUnixTimeSeconds(),
            ["iat"] = now.ToUnixTimeSeconds(), ["auth_time"] = now.ToUnixTimeSeconds(), ["https://slack.com/user_id"] = grant.UserId,
            ["https://slack.com/team_id"] = grant.TeamId, ["https://slack.com/team_name"] = "Test workspace", ["name"] = grant.Name
        };
        static string Part(string json) => System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));
        var unsigned = Part("""{"typ":"JWT","alg":"RS256","kid":"fake"}""") + "." + Part(claims.ToJsonString());
        var signature = _idTokenKey.SignData(Encoding.ASCII.GetBytes(unsigned), System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        return Success(new JsonObject
        {
            ["access_token"] = "xoxp-" + grant.UserId.ToLowerInvariant(), ["token_type"] = "Bearer",
            ["id_token"] = unsigned + "." + System.Buffers.Text.Base64Url.EncodeToString(signature)
        });
    }

    // OAuth client credentials by HTTP Basic or as arguments.
    private (string ClientId, SlackOAuthClient Client) Client(JsonObject arguments, HttpRequest request)
    {
        var (clientId, clientSecret) = (Text(arguments, "client_id"), Text(arguments, "client_secret"));
        if (AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var header) && header is { Scheme: "Basic", Parameter: { } encoded })
        {
            var pair = Encoding.UTF8.GetString(Convert.FromBase64String(encoded)).Split(':', 2);
            (clientId, clientSecret) = (pair[0], pair.Length > 1 ? pair[1] : null);
        }
        if (clientId is null || !_oauthClients.TryGetValue(clientId, out var client)) throw new SlackApiError("invalid_client_id");
        if (clientSecret != client.ClientSecret) throw new SlackApiError("bad_client_secret");
        return (clientId, client);
    }

    // https://docs.slack.dev/reference/methods/auth.test — the bot token response.
    private static JsonObject AuthTest(SlackBotToken bot) => Success(new JsonObject
    {
        ["url"] = $"https://{bot.TeamId.ToLowerInvariant()}.slack.test/", ["team"] = bot.TeamName, ["user"] = "bot",
        ["team_id"] = bot.TeamId, ["user_id"] = bot.BotUserId, ["bot_id"] = bot.BotId
    });

    // https://docs.slack.dev/reference/methods/apps.connections.open — a single-use WebSocket URL for the app.
    private JsonObject ConnectionsOpen(string? token)
    {
        if (token is null) throw new SlackApiError("not_authed");
        if (_revokedTokens.Contains(token)) throw new SlackApiError("token_revoked");
        if (_botTokens.ContainsKey(token)) throw new SlackApiError("not_allowed_token_type");
        if (!_appTokens.TryGetValue(token, out var appId)) throw new SlackApiError("invalid_auth");
        var ticket = SocketMode.IssueTicket(appId);
        return Success(new JsonObject { ["url"] = $"wss://{Address.Authority}/link/?ticket={ticket}&app_id={appId}" });
    }

    // https://docs.slack.dev/reference/methods/users.info — the user's names; the profile's display name is empty when none is set.
    private JsonObject UserInfo(SlackBotToken bot, JsonObject arguments)
    {
        var id = Required(arguments, "user", "user_not_found");
        if (!_users.TryGetValue(id, out var user)) throw new SlackApiError("user_not_found");
        return Success(new JsonObject
        {
            ["user"] = new JsonObject
            {
                ["id"] = user.Id, ["team_id"] = bot.TeamId, ["name"] = user.Name, ["real_name"] = user.RealName,
                ["profile"] = new JsonObject { ["real_name"] = user.RealName, ["display_name"] = user.DisplayName ?? "" }
            }
        });
    }

    // https://docs.slack.dev/reference/methods/conversations.list — the added channels a page at a time, the cursor the next index; archived
    // ones only without exclude_archived, private ones only when asked for and the bot is in them.
    private JsonObject ConversationsList(SlackBotToken bot, string token, JsonObject arguments)
    {
        if (_withheldScopes.Contains((token, "channels:read"))) throw new SlackApiError("missing_scope");
        var types = (Text(arguments, "types") ?? "public_channel").Split(',');
        var archived = Text(arguments, "exclude_archived") is not ("true" or "1");
        var limit = int.TryParse(Text(arguments, "limit"), out var requested) ? Math.Clamp(requested, 1, 1000) : 100;
        var start = int.TryParse(Text(arguments, "cursor"), out var cursor) ? cursor : 0;
        var visible = _channels.Where(x => (archived || !x.Archived) && (x.Private ? types.Contains("private_channel") && x.Member : types.Contains("public_channel"))).ToList();
        var page = visible.Skip(start).Take(limit).ToList();
        var next = start + page.Count < visible.Count ? (start + page.Count).ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        return Success(new JsonObject
        {
            ["channels"] = new JsonArray([.. page.Select(x => (JsonNode)new JsonObject
            {
                ["id"] = x.Id, ["name"] = x.Name, ["is_channel"] = !x.Private, ["is_group"] = x.Private, ["is_private"] = x.Private, ["is_member"] = x.Member,
                ["is_archived"] = x.Archived, ["is_ext_shared"] = x.ExternallyShared, ["context_team_id"] = bot.TeamId
            })]),
            ["response_metadata"] = new JsonObject { ["next_cursor"] = next }
        });
    }

    /// <summary>The app's direct message channel with a user, as the fake names it: <c>U0ADA</c>'s is <c>D0ADA</c>.</summary>
    public static string DirectMessageOf(string user) => "D" + user[1..];

    // https://docs.slack.dev/reference/methods/chat.postMessage — a user ID as the channel posts in the app's direct message with the user.
    private JsonObject PostMessage(SlackBotToken bot, JsonObject arguments)
    {
        var channel = Required(arguments, "channel", "channel_not_found");
        if (channel[0] is 'U' or 'W') channel = DirectMessageOf(channel);
        var (text, markdown, blocks) = (Text(arguments, "text"), Text(arguments, "markdown_text"), JsonArgument(arguments, "blocks"));
        if (text is null && markdown is null && blocks is null) throw new SlackApiError("no_text");
        CheckBlocks(blocks);
        var message = new SlackMessage(channel, NextTs(), Text(arguments, "thread_ts"), bot.AppId, text, markdown, blocks);
        _messages.Add(message);
        return Success(new JsonObject
        {
            ["channel"] = channel, ["ts"] = message.Ts,
            ["message"] = BotMessage(bot, message.Ts, text ?? markdown ?? "", message.ThreadTs)
        });
    }

    // https://docs.slack.dev/reference/methods/chat.update — replaces the content of a message the app posted; updates are counted. A stopped
    // stream is a message from then on: its first update adds it to the messages; an open one is refused, as Slack does.
    private JsonObject UpdateMessage(SlackBotToken bot, JsonObject arguments)
    {
        var channel = Required(arguments, "channel", "channel_not_found");
        var ts = Required(arguments, "ts", "message_not_found");
        if (_streams.TryGetValue((channel, ts), out var stream) && !_messages.Any(x => x.Channel == channel && x.Ts == ts))
        {
            if (stream.State == SlackStreamState.Streaming) throw new SlackApiError("streaming_state_conflict");
            _messages.Add(new SlackMessage(channel, ts, stream.ThreadTs, stream.AppId, stream.Text, null, stream.StopBlocks));
        }
        var index = _messages.FindIndex(x => x.Channel == channel && x.Ts == ts);
        if (index < 0) throw new SlackApiError("message_not_found");
        if (_messages[index].AppId != bot.AppId) throw new SlackApiError("cant_update_message");
        var (text, markdown, blocks) = (Text(arguments, "text"), Text(arguments, "markdown_text"), JsonArgument(arguments, "blocks"));
        if (text is null && markdown is null && blocks is null) throw new SlackApiError("no_text");
        CheckBlocks(blocks);
        var message = _messages[index] = _messages[index] with { Text = text, MarkdownText = markdown, Blocks = blocks, Updates = _messages[index].Updates + 1 };
        return Success(new JsonObject
        {
            ["channel"] = channel, ["ts"] = ts, ["text"] = text ?? markdown ?? "",
            ["message"] = BotMessage(bot, ts, text ?? markdown ?? "", message.ThreadTs)
        });
    }

    // At most 50 blocks, 12,000 characters across a message's markdown blocks (https://docs.slack.dev/reference/block-kit/blocks/markdown-block)
    // and task details, which Slack refuses with msg_blocks_too_long between 12,100 and 13,000; plan blocks
    // (https://docs.slack.dev/reference/block-kit/blocks/plan-block): a title and 1–50 tasks with unique IDs, titles, known statuses and rich
    // text details when given; citation elements in rich text (https://docs.slack.dev/reference/block-kit/block-elements/citation-element): a URL, text,
    // index and details of a known citation type; actions blocks (https://docs.slack.dev/reference/block-kit/blocks/actions-block): 1–25 buttons
    // with plain text, an action ID and an absolute URL when given.
    private static void CheckBlocks(JsonNode? blocks)
    {
        if (blocks is null) return;
        if (blocks is not JsonArray { Count: <= 50 } list || list.Any(block => block is not JsonObject item || Text(item, "type") is null))
            throw new SlackApiError("invalid_blocks");
        if (list.OfType<JsonObject>().Where(block => Text(block, "type") == "markdown").Sum(block => Text(block, "text")?.Length ?? 0)
            + list.OfType<JsonObject>().Where(block => Text(block, "type") == "plan" && block["tasks"] is JsonArray).SelectMany(block => block["tasks"]!.AsArray())
                .OfType<JsonObject>().Where(task => task["details"] is JsonObject).SelectMany(task => Descendants((JsonObject)task["details"]!))
                .Where(element => Text(element, "type") == "text").Sum(element => Text(element, "text")?.Length ?? 0) > MarkdownBlockLimit)
            throw new SlackApiError("msg_blocks_too_long");
        foreach (var citation in list.OfType<JsonObject>().Where(block => Text(block, "type") == "rich_text").SelectMany(Descendants)
                     .Where(element => Text(element, "type") == "citation"))
            if (Text(citation, "url") is not { Length: > 0 } || Text(citation, "text") is not { Length: > 0 } || citation["index"]?.GetValueKind() != JsonValueKind.Number
                || citation["details"] is not JsonObject details
                || Text(details, "citation_type") is not ("file" or "external" or "web" or "message" or "memory"))
                throw new SlackApiError("invalid_blocks");
        foreach (var actions in list.OfType<JsonObject>().Where(block => Text(block, "type") == "actions"))
            if (actions["elements"] is not JsonArray { Count: >= 1 and <= 25 } buttons || buttons.Any(button => button is not JsonObject element
                    || Text(element, "type") != "button" || Text(element, "action_id") is not { Length: > 0 }
                    || element["text"] is not JsonObject label || Text(label, "type") != "plain_text" || Text(label, "text") is not { Length: > 0 }
                    || Text(element, "url") is { } url && !Uri.TryCreate(url, UriKind.Absolute, out _)))
                throw new SlackApiError("invalid_blocks");
        foreach (var plan in list.OfType<JsonObject>().Where(block => Text(block, "type") == "plan"))
        {
            if (Text(plan, "title") is not { Length: > 0 } || plan["tasks"] is not JsonArray { Count: >= 1 and <= 50 } tasks
                || tasks.Any(task => task is not JsonObject card || Text(card, "task_id") is not { Length: > 0 } || Text(card, "title") is not { Length: > 0 }
                    || Text(card, "status") is not ("pending" or "in_progress" or "complete" or "error")
                    || card["details"] is { } details && (details is not JsonObject text || Text(text, "type") != "rich_text"))
                || tasks.Select(task => Text((JsonObject)task!, "task_id")).Distinct().Count() != tasks.Count)
                throw new SlackApiError("invalid_blocks");
        }
    }

    private static IEnumerable<JsonObject> Descendants(JsonObject element) =>
        element["elements"] is JsonArray children ? children.OfType<JsonObject>().SelectMany(child => Descendants(child).Prepend(child)) : [];

    // https://docs.slack.dev/reference/methods/chat.postEphemeral — shown only to the user, in the channel or thread.
    private JsonObject PostEphemeral(SlackBotToken bot, JsonObject arguments)
    {
        var channel = Required(arguments, "channel", "channel_not_found");
        var user = Required(arguments, "user", "user_not_in_channel");
        var (text, blocks) = (Text(arguments, "text"), JsonArgument(arguments, "blocks"));
        if (text is null && blocks is null) throw new SlackApiError("no_text");
        CheckBlocks(blocks);
        var message = new SlackEphemeral(channel, user, NextTs(), Text(arguments, "thread_ts"), bot.AppId, text, blocks);
        _ephemerals.Add(message);
        return Success(new JsonObject { ["message_ts"] = message.Ts });
    }

    // https://docs.slack.dev/reference/methods/chat.startStream — a reply in a thread; channels (not DMs) need the recipient.
    private JsonObject StartStream(SlackBotToken bot, JsonObject arguments)
    {
        var channel = Required(arguments, "channel", "channel_not_found");
        var threadTs = Text(arguments, "thread_ts") is { Length: > 0 } thread && thread != "0" ? thread : throw new SlackApiError("invalid_thread_ts");
        var (recipientUser, recipientTeam) = (Text(arguments, "recipient_user_id"), Text(arguments, "recipient_team_id"));
        if (!channel.StartsWith('D'))
        {
            if (recipientUser is null) throw new SlackApiError("missing_recipient_user_id");
            if (recipientTeam is null) throw new SlackApiError("missing_recipient_team_id");
        }
        var displayMode = Text(arguments, "task_display_mode") ?? "timeline";
        if (displayMode is not ("timeline" or "plan")) throw new SlackApiError("invalid_arguments");
        var stream = new SlackStream(channel, NextTs(), threadTs, bot.AppId, recipientUser, recipientTeam, null, "", [], 0, SlackStreamState.Streaming, null)
        {
            TaskDisplayMode = displayMode
        };
        stream = Append(stream, arguments, contentRequired: false);
        _streams[(channel, stream.Ts)] = stream;
        return Success(new JsonObject { ["channel"] = channel, ["ts"] = stream.Ts });
    }

    // https://docs.slack.dev/reference/methods/chat.appendStream
    private JsonObject AppendStream(SlackBotToken bot, JsonObject arguments)
    {
        var stream = Append(OpenStream(bot, arguments), arguments, contentRequired: true);
        _streams[(stream.Channel, stream.Ts)] = stream with { Appends = stream.Appends + 1 };
        return Success(new JsonObject { ["channel"] = stream.Channel, ["ts"] = stream.Ts });
    }

    // https://docs.slack.dev/reference/methods/chat.stopStream — session_status defaults to active.
    private JsonObject StopStream(SlackBotToken bot, JsonObject arguments)
    {
        var blocks = JsonArgument(arguments, "blocks");
        CheckBlocks(blocks);
        var stream = Append(OpenStream(bot, arguments), arguments, contentRequired: false) with { State = SlackStreamState.Stopped, StopBlocks = blocks };
        _streams[(stream.Channel, stream.Ts)] = stream;
        var status = Text(arguments, "session_status") ?? "active";
        if (!SessionStatuses.Contains(status)) throw new SlackApiError("invalid_arguments");
        if (_sessions.TryGetValue((stream.Channel, stream.ThreadTs), out var session)) _sessions[(stream.Channel, stream.ThreadTs)] = session with { Status = status };
        return Success(new JsonObject
        {
            ["channel"] = stream.Channel, ["ts"] = stream.Ts, ["message"] = BotMessage(bot, stream.Ts, stream.Text, stream.ThreadTs)
        });
    }

    private SlackStream OpenStream(SlackBotToken bot, JsonObject arguments)
    {
        var channel = Required(arguments, "channel", "channel_not_found");
        var ts = Required(arguments, "ts", "message_not_found");
        var stream = _streams.GetValueOrDefault((channel, ts)) ?? throw new SlackApiError("message_not_found");
        if (stream.AppId != bot.AppId) throw new SlackApiError("message_not_owned_by_app");
        return stream.State switch
        {
            SlackStreamState.Stopped => throw new SlackApiError("message_not_in_streaming_state"),
            SlackStreamState.StoppedByUser => throw new SlackApiError("stopped_by_user"),
            _ => stream
        };
    }

    // A stream uses either markdown_text or chunks for all its calls; its Markdown totals at most 12,000 characters.
    private static SlackStream Append(SlackStream stream, JsonObject arguments, bool contentRequired)
    {
        var markdown = Text(arguments, "markdown_text");
        var chunks = JsonArgument(arguments, "chunks") as JsonArray;
        if (markdown is not null && chunks is not null) throw new SlackApiError("cannot_provide_both_markdown_text_and_chunks");
        if (markdown is null && chunks is null)
            return contentRequired ? throw new SlackApiError("markdown_text_or_chunks_required") : stream;
        var mode = markdown is not null ? "markdown_text" : "chunks";
        if (stream.Mode is not null && stream.Mode != mode) throw new SlackApiError("streaming_mode_mismatch");
        if (chunks is not null && chunks.OfType<JsonObject>().Any(chunk => Text(chunk, "type") == "plan_update" && Text(chunk, "title") is not { Length: > 0 }))
            throw new SlackApiError("invalid_chunks");
        var added = markdown ?? string.Concat(chunks!.OfType<JsonObject>()
            .Where(chunk => Text(chunk, "type") == "markdown_text").Select(chunk => Text(chunk, "text")));
        if (stream.Text.Length + added.Length > StreamTextLimit) throw new SlackApiError("msg_too_long");
        return stream with
        {
            Mode = mode, Text = stream.Text + added, Chunks = chunks is null ? stream.Chunks : [.. stream.Chunks, .. chunks.Select(chunk => chunk!.DeepClone())]
        };
    }

    // https://docs.slack.dev/reference/methods/agents.sessions.setStatus — creates the session; title and initiator only then.
    // Session channels (no thread_ts) are not modelled: every session is a thread.
    private JsonObject SetSessionStatus(SlackBotToken bot, JsonObject arguments)
    {
        var channel = Required(arguments, "channel_id", "channel_not_found");
        var status = Required(arguments, "status", "invalid_status");
        if (!SessionStatuses.Contains(status)) throw new SlackApiError("invalid_status");
        var threadTs = Required(arguments, "thread_ts", "thread_ts_required");
        var session = _sessions.GetValueOrDefault((channel, threadTs)) is { } existing
            ? existing with { Status = status }
            : new SlackSession(channel, threadTs, status, Text(arguments, "title"), Text(arguments, "initiator_user_id"));
        _sessions[(channel, threadTs)] = session;
        return Success(new JsonObject { ["status"] = status, ["agent_status"] = status, ["title"] = session.Title });
    }

    // https://docs.slack.dev/reference/methods/assistant.threads.setSuggestedPrompts — up to four prompts, each a title and message.
    private JsonObject SetSuggestedPrompts(SlackBotToken bot, JsonObject arguments)
    {
        var channel = Required(arguments, "channel_id", "channel_not_found");
        if (JsonArgument(arguments, "prompts") is not JsonArray { Count: >= 1 and <= 4 } prompts
            || prompts.Any(prompt => prompt is not JsonObject item || Text(item, "title") is null || Text(item, "message") is null))
            throw new SlackApiError("invalid_arguments");
        _prompts.Add(new SlackSuggestedPrompts(channel, Text(arguments, "thread_ts"), Text(arguments, "title"), (JsonArray)prompts.DeepClone()));
        return Success(new JsonObject());
    }

    // https://docs.slack.dev/reference/methods/files.getUploadURLExternal
    private JsonObject GetUploadUrl(SlackBotToken bot, JsonObject arguments)
    {
        var fileName = Required(arguments, "filename", "invalid_arguments");
        var length = int.TryParse(Text(arguments, "length"), out var bytes) && bytes > 0 ? bytes : throw new SlackApiError("invalid_arguments");
        var file = new SlackFile($"F{Interlocked.Increment(ref _sequence):D9}", fileName, length, Text(arguments, "alt_txt"),
            Text(arguments, "snippet_type"), null, false, null, null, null, null);
        _files[file.Id] = file;
        return Success(new JsonObject { ["upload_url"] = new Uri(Address, $"upload/v1/{file.Id}").ToString(), ["file_id"] = file.Id });
    }

    // https://docs.slack.dev/reference/methods/files.completeUploadExternal — each uploaded file completes once.
    private JsonObject CompleteUpload(SlackBotToken bot, JsonObject arguments)
    {
        if (JsonArgument(arguments, "files") is not JsonArray { Count: > 0 } requested) throw new SlackApiError("invalid_arguments");
        var completed = new JsonArray();
        foreach (var item in requested.OfType<JsonObject>())
        {
            var id = Text(item, "id");
            if (id is null || !_files.TryGetValue(id, out var file) || file.Content is null || file.Completed) throw new SlackApiError("file_not_found");
            _files[id] = file with
            {
                Completed = true, Title = Text(item, "title"), ChannelId = Text(arguments, "channel_id"),
                ThreadTs = Text(arguments, "thread_ts"), InitialComment = Text(arguments, "initial_comment")
            };
            completed.Add(new JsonObject { ["id"] = id, ["title"] = Text(item, "title") ?? file.FileName });
        }
        return Success(new JsonObject { ["files"] = completed });
    }

    // The upload URL takes raw bytes or a multipart form and answers 200 (https://docs.slack.dev/reference/methods/files.getUploadURLExternal#usage-info).
    private async Task HandleUploadAsync(HttpContext context)
    {
        var fileId = (string)context.Request.RouteValues["fileId"]!;
        var fault = Record(new SlackApiCall(UploadMethod, context.Request.Method, null, context.Request.ContentType, new JsonObject { ["file_id"] = fileId }, ""));
        if (await ApplyFaultAsync(context, fault)) return;
        byte[] content;
        if (context.Request.HasFormContentType)
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            using var buffer = new MemoryStream();
            if (form.Files.FirstOrDefault() is { } part) await part.CopyToAsync(buffer, context.RequestAborted);
            content = buffer.ToArray();
        }
        else
        {
            using var buffer = new MemoryStream();
            await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
            content = buffer.ToArray();
        }
        bool known;
        lock (_gate)
        {
            known = _files.TryGetValue(fileId, out var file) && !file.Completed;
            if (known) _files[fileId] = file! with { Content = content };
        }
        Changed();
        if (fault is SlackFault.Dropped) { context.Abort(); return; }
        context.Response.StatusCode = known ? StatusCodes.Status200OK : StatusCodes.Status404NotFound;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(known ? $"OK - {content.Length}" : "Not found", context.RequestAborted);
    }

    private static JsonObject BotMessage(SlackBotToken bot, string ts, string text, string? threadTs) => new()
    {
        ["type"] = "message", ["subtype"] = "bot_message", ["text"] = text, ["bot_id"] = bot.BotId, ["ts"] = ts, ["thread_ts"] = threadTs
    };

    private string NextTs() => $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.{Interlocked.Increment(ref _sequence) % 1_000_000:D6}";

    private static string Required(JsonObject arguments, string name, string error) =>
        Text(arguments, name) is { Length: > 0 } value ? value : throw new SlackApiError(error);

    // Arrays and objects are JSON in a JSON body and JSON-encoded strings in a form or query string.
    private static JsonNode? JsonArgument(JsonObject arguments, string name) => arguments[name] switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) => Parse(text),
        var node => node
    };

    private static JsonNode? Parse(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { throw new SlackApiError("invalid_arguments"); }
    }

    private static JsonObject Success(JsonObject fields)
    {
        var response = new JsonObject { ["ok"] = true };
        foreach (var (name, value) in fields) response[name] = value?.DeepClone();
        return response;
    }

    private static JsonObject Failure(string code) => new() { ["ok"] = false, ["error"] = code };

    private sealed class SlackApiError(string code) : Exception(code)
    {
        public string Code { get; } = code;
    }
}
