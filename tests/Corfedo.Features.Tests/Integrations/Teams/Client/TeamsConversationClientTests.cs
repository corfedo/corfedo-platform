using System.Net;
using System.Text.Json.Serialization;
using Corfedo.Features.Integrations.Teams.Client;
using ConnectorRefusal = Corfedo.Features.Integrations.Teams.Client.TeamsRefusal;
using Corfedo.Testing.Time;
using Corfedo.Testing.Teams;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Apps.Schema.Entities;
using Microsoft.Teams.Core;
using Microsoft.Teams.Core.Http;
using Microsoft.Teams.Core.Schema;

namespace Corfedo.Features.Tests.Integrations.Teams.Client;

// Microsoft.Teams.Core 2.2.1's ConversationClient against the fake: one client and HttpClient for every app, with the app token and
// service URL given per call, and refusals turned into typed failures by a handler under the client.
[Trait("Category", "Integration")]
public sealed class TeamsConversationClientTests
{
    private const string TenantA = "6f0c3a41-0000-4000-8000-00000000000a", TenantB = "6f0c3a41-0000-4000-8000-00000000000b";

    private sealed class Lab : IAsyncDisposable
    {
        public required TeamsFake Fake { get; init; }
        public required TeamsBot Bot { get; init; }
        public required TeamsUser Alex { get; init; }
        public required TeamsUser Blake { get; init; }
        public required ConversationClient Client { get; init; }
        public Uri ServiceUrl => Fake.ServiceUrl(Alex.TenantId);

        public static async Task<Lab> StartAsync(TimeProvider? time = null, bool typedFailures = true)
        {
            var fake = await TeamsFake.StartAsync(time);
            var bot = fake.RegisterBot(TenantA, "Corfedo Lab");
            fake.AddSecret(bot, "secret-1");
            var msal = TeamsClientFixture.Msal(fake, bot, secret: "secret-1");
            var client = TeamsClientFixture.Conversations(fake, async _ => (await TeamsClientFixture.AppToken(msal, CancellationToken.None)).AccessToken, typedFailures);
            return new Lab { Fake = fake, Bot = bot, Alex = fake.AddUser(TenantA, "Alex Tester"), Blake = fake.AddUser(TenantA, "Blake Tester"), Client = client };
        }

        public ValueTask DisposeAsync() => Fake.DisposeAsync();
    }

    [Fact]
    public async Task Send_reply_update_and_delete_take_the_conversation_token_and_service_url_per_call()
    {
        await using var lab = await Lab.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        // A second app in another tenant shares the client; each call names its app and service URL.
        var other = lab.Fake.RegisterBot(TenantB, "Other");
        lab.Fake.AddSecret(other, "secret-b");
        var otherMsal = TeamsClientFixture.Msal(lab.Fake, other, secret: "secret-b");
        var tokens = new Dictionary<string, Microsoft.Identity.Client.IConfidentialClientApplication>
        {
            [lab.Bot.AppId] = TeamsClientFixture.Msal(lab.Fake, lab.Bot, secret: "secret-1"), [other.AppId] = otherMsal
        };
        var client = TeamsClientFixture.Conversations(lab.Fake, async appId => (await TeamsClientFixture.AppToken(tokens[appId], cancel)).AccessToken);
        var chat = lab.Fake.AddPersonalChat(lab.Bot, lab.Alex);
        var otherChat = lab.Fake.AddPersonalChat(other, lab.Fake.AddUser(TenantB, "Casey"));

        var sent = await client.SendActivityAsync(chat.Id, new MessageActivityInput().WithText("Hello"), lab.ServiceUrl,
            requestContext: TeamsClientFixture.As(lab.Bot), cancellationToken: cancel);
        var reply = await client.SendActivityAsync(otherChat.Id, new MessageActivityInput { ReplyToId = "1795386972974" }.WithText("Hi"),
            lab.Fake.ServiceUrl(TenantB), requestContext: TeamsClientFixture.As(other), cancellationToken: cancel);
        var updated = await client.UpdateActivityAsync(chat.Id, sent!.Id!, new MessageActivityInput().WithText("Edited"), lab.ServiceUrl,
            requestContext: TeamsClientFixture.As(lab.Bot), cancellationToken: cancel);
        await client.DeleteActivityAsync(otherChat.Id, reply!.Id!, lab.Fake.ServiceUrl(TenantB), requestContext: TeamsClientFixture.As(other), cancellationToken: cancel);

        Assert.Equal(sent.Id, updated.Id);
        Assert.Equal(("Edited", 1), (lab.Fake.Activity(sent.Id!)!.Text, lab.Fake.Activity(sent.Id!)!.Updates));
        Assert.True(lab.Fake.Activity(reply.Id!)!.Deleted);
        Assert.Equal("1795386972974", (string?)lab.Fake.Activity(reply.Id!)!.Activity["replyToId"]);
        // The 131-character personal chat ID travels escaped in the path, with a trailing slash after "activities".
        var send = lab.Fake.CallsTo(TeamsOperations.SendActivity)[0];
        Assert.Equal(131, chat.Id.Length);
        Assert.EndsWith($"/v3/conversations/{Uri.EscapeDataString(chat.Id)}/activities/", send.Path);
        Assert.Equal(2, lab.Fake.CallsTo(TeamsOperations.Token).Count);
    }

    [Fact]
    public async Task A_stream_opens_streams_and_ends_with_a_final_message_built_from_the_package_models()
    {
        await using var lab = await Lab.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        var chat = lab.Fake.AddPersonalChat(lab.Bot, lab.Alex);
        var context = TeamsClientFixture.As(lab.Bot);

        var opened = await lab.Client.SendActivityAsync(chat.Id, TeamsClientFixture.Typing("Searching the code", StreamTypes.Informative, null, 1), lab.ServiceUrl, requestContext: context, cancellationToken: cancel);
        var streamId = opened!.Id!;
        var chunk = await lab.Client.SendActivityAsync(chat.Id, TeamsClientFixture.Typing("The parser ", StreamTypes.Streaming, streamId, 2), lab.ServiceUrl, requestContext: context, cancellationToken: cancel);
        var final = new MessageActivityInput().WithText("The parser retries three times [1].", TextFormats.ExtendedMarkdown)
            .AddAIGenerated().AddFeedback(false)
            .AddCitation(1, new CitationAppearance { Name = "src/Parser.cs", Abstract = "Lines 10-20", Url = new Uri("https://corfedo.example/threads/1") });
        final.Entities!.Add(new StreamInfoEntity { StreamId = streamId, StreamType = StreamTypes.Final });
        var ended = await lab.Client.SendActivityAsync(chat.Id, final, lab.ServiceUrl, requestContext: context, cancellationToken: cancel);

        // 202 with an empty body: the package returns null, and the final message has no ID of its own.
        Assert.Null(chunk);
        Assert.Null(ended);
        var stream = lab.Fake.Stream(streamId);
        Assert.Equal((TeamsStreamState.Final, "The parser ", 3), (stream.State, stream.Text, stream.Requests));
        var calls = lab.Fake.CallsTo(TeamsOperations.SendActivity).Select(call => call.Json!).ToList();
        Assert.Equal(["typing", "typing", "message"], calls.Select(json => (string)json["type"]!));
        var info = calls[1]["entities"]![0]!;
        Assert.Equal(("streaminfo", "streaming", streamId, 2), ((string)info["type"]!, (string)info["streamType"]!, (string)info["streamId"]!, (int)info["streamSequence"]!));
        Assert.Equal("extendedmarkdown", (string)calls[2]["textFormat"]!);
        var finalInfo = calls[2]["entities"]!.AsArray().Single(e => (string)e!["type"]! == "streaminfo")!;
        Assert.Null(finalInfo["streamSequence"]);
        var message = calls[2]["entities"]!.AsArray().Single(e => (string)e!["type"]! == "https://schema.org/Message")!;
        Assert.Equal(("Message", "https://schema.org"), ((string)message["@type"]!, (string)message["@context"]!));
        Assert.Contains("AIGeneratedContent", message["additionalType"]!.AsArray().Select(value => (string)value!));
        var claim = message["citation"]![0]!;
        Assert.Equal(("Claim", 1, "DigitalDocument", "src/Parser.cs", "Lines 10-20"), ((string)claim["@type"]!, (int)claim["position"]!,
            (string)claim["appearance"]!["@type"]!, (string)claim["appearance"]!["name"]!, (string)claim["appearance"]!["abstract"]!));
        Assert.False((bool)calls[2]["channelData"]!["feedbackLoopEnabled"]!);
    }

    [Fact]
    public async Task Stream_refusals_follow_teams_rules()
    {
        var time = new TestTimeProvider();
        await using var lab = await Lab.StartAsync(time);
        var cancel = TestContext.Current.CancellationToken;
        var chat = lab.Fake.AddPersonalChat(lab.Bot, lab.Alex);
        var context = TeamsClientFixture.As(lab.Bot);
        Task<SendActivityResponse?> Chunk(string streamId, int sequence, string text) => lab.Client.SendActivityAsync(chat.Id,
            TeamsClientFixture.Typing(text, StreamTypes.Streaming, streamId, sequence), lab.ServiceUrl,
            requestContext: context, cancellationToken: cancel);
        async Task<string> Open() => (await lab.Client.SendActivityAsync(chat.Id, TeamsClientFixture.Typing("Working", StreamTypes.Informative, null, 1), lab.ServiceUrl, requestContext: context, cancellationToken: cancel))!.Id!;

        var first = await Open();
        await Chunk(first, 2, "One");
        var rewrite = await Assert.ThrowsAsync<TeamsRefusal>(() => Chunk(first, 3, "Two"));
        Assert.Equal((HttpStatusCode.Forbidden, "ContentStreamNotAllowed", "Request streamed content should contain the previously streamed content"),
            (rewrite.Status, rewrite.Code, rewrite.Reason));
        // A sequence that is not above the last accepted one is dropped with 202 and an error body, which the package returns as a
        // response without an ID, like a success; a gap is accepted (the fake's choice).
        Assert.Null((await Chunk(first, 2, "One more"))!.Id);
        await Chunk(first, 7, "One, then seven");
        Assert.Equal((1, "One, then seven"), (lab.Fake.Stream(first).Dropped, lab.Fake.Stream(first).Text));
        // One open stream per conversation.
        var second = await Assert.ThrowsAsync<TeamsRefusal>(Open);
        Assert.Equal("Content stream is not allowed", second.Reason);

        lab.Fake.StopStreamByUser(first);
        var stopped = await Assert.ThrowsAsync<TeamsRefusal>(() => Chunk(first, 8, "One, then seven, eight"));
        Assert.Equal("Content stream was cancelled by user.", stopped.Reason);

        // One request per second per stream, when the limit is on.
        lab.Fake.LimitStreams(TimeSpan.FromSeconds(1));
        var paced = await Open();
        Assert.Equal(TimeSpan.FromSeconds(1), (await Assert.ThrowsAsync<TeamsRefusal>(() => Chunk(paced, 2, "Fast"))).RetryAfter);
        time.Advance(TimeSpan.FromSeconds(1));
        await Chunk(paced, 2, "Paced");
        lab.Fake.StopStreamByUser(paced);

        var timed = await Open();
        time.Advance(TeamsFake.StreamLifetime);
        var late = await Assert.ThrowsAsync<TeamsRefusal>(() => Chunk(timed, 2, "Late"));
        Assert.Equal("Content stream finished due to exceeded streaming time.", late.Reason);
    }

    [Fact]
    public async Task Refusals_carry_status_code_message_and_retry_after_through_the_handler()
    {
        await using var lab = await Lab.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        var chat = lab.Fake.AddPersonalChat(lab.Bot, lab.Alex);
        var group = lab.Fake.AddGroupChat(lab.Bot, [lab.Alex, lab.Blake]);
        Task<SendActivityResponse?> Send(TeamsFakeConversation conversation, string text = "Hello") => lab.Client.SendActivityAsync(conversation.Id,
            new MessageActivityInput().WithText(text), lab.ServiceUrl, requestContext: TeamsClientFixture.As(lab.Bot), cancellationToken: cancel);

        lab.Fake.Inject(TeamsOperations.SendActivity, TeamsFault.Throttled(TimeSpan.FromSeconds(3)));
        var throttled = await Assert.ThrowsAsync<TeamsRefusal>(() => Send(chat));
        Assert.Equal((HttpStatusCode.TooManyRequests, null, "\"API calls quota exceeded\"", TimeSpan.FromSeconds(3)),
            (throttled.Status, throttled.Code, throttled.Reason, throttled.RetryAfter));

        // Per conversation: a third send within the window is throttled; another conversation is not.
        lab.Fake.LimitConversations(2, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(2));
        await Send(group); await Send(group);
        Assert.Equal(TimeSpan.FromSeconds(2), (await Assert.ThrowsAsync<TeamsRefusal>(() => Send(group))).RetryAfter);
        lab.Fake.LimitConversations(int.MaxValue, TimeSpan.FromMinutes(1), TimeSpan.Zero);

        var tooBig = await Assert.ThrowsAsync<TeamsRefusal>(() => Send(chat, new string('a', 60_000)));
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "MessageSizeTooBig"), (tooBig.Status, tooBig.Code));

        lab.Fake.RemoveBot(lab.Bot, group);
        Assert.Equal("BotNotInConversationRoster", (await Assert.ThrowsAsync<TeamsRefusal>(() => Send(group))).Code);
        lab.Fake.BlockBot(lab.Alex, lab.Bot);
        Assert.Equal("ConversationBlockedByUser", (await Assert.ThrowsAsync<TeamsRefusal>(() => Send(chat))).Code);
        lab.Fake.DisableBot(TenantA, lab.Bot);
        var disabled = await Assert.ThrowsAsync<TeamsRefusal>(() => Send(chat));
        Assert.Equal((HttpStatusCode.Forbidden, "BotDisabledByAdmin"), (disabled.Status, disabled.Code));
    }

    [Fact]
    public async Task Without_the_handler_a_refusal_is_an_http_request_exception_without_retry_after()
    {
        await using var lab = await Lab.StartAsync(typedFailures: false);
        var cancel = TestContext.Current.CancellationToken;
        var chat = lab.Fake.AddPersonalChat(lab.Bot, lab.Alex);
        lab.Fake.Inject(TeamsOperations.SendActivity, TeamsFault.Throttled(TimeSpan.FromSeconds(7)));

        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => lab.Client.SendActivityAsync(chat.Id,
            new MessageActivityInput().WithText("Hello"), lab.ServiceUrl, requestContext: TeamsClientFixture.As(lab.Bot), cancellationToken: cancel));

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("Error sending activity TooManyRequests. \"API calls quota exceeded\"", refused.Message);
        Assert.DoesNotContain("7", refused.Message);
    }

    [Fact]
    public async Task Targeted_messages_are_sent_and_updated_in_place_and_refused_in_a_personal_chat()
    {
        await using var lab = await Lab.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        var group = lab.Fake.AddGroupChat(lab.Bot, [lab.Alex, lab.Blake]);
        var chat = lab.Fake.AddPersonalChat(lab.Bot, lab.Alex);
        var context = TeamsClientFixture.As(lab.Bot);
        var alex = new TeamsChannelAccount { Id = lab.Alex.Id, Name = lab.Alex.Name };

        var sent = await lab.Client.SendActivityAsync(group.Id, new MessageActivityInput().WithText("Link your account").WithRecipient(alex, isTargeted: true),
            lab.ServiceUrl, isTargeted: true, requestContext: context, cancellationToken: cancel);
        await lab.Client.UpdateActivityAsync(group.Id, sent!.Id!, new MessageActivityInput().WithText("Linked"), lab.ServiceUrl, isTargeted: true,
            requestContext: context, cancellationToken: cancel);
        var personal = await Assert.ThrowsAsync<TeamsRefusal>(() => lab.Client.SendActivityAsync(chat.Id,
            new MessageActivityInput().WithText("Private").WithRecipient(alex, isTargeted: true), lab.ServiceUrl, isTargeted: true,
            requestContext: context, cancellationToken: cancel));

        var activity = lab.Fake.Activity(sent.Id!)!;
        Assert.Equal((lab.Alex.Id, "Linked"), (activity.TargetedTo, activity.Text));
        Assert.Equal("?isTargetedActivity=true", lab.Fake.CallsTo(TeamsOperations.SendActivity)[0].Query);
        Assert.Equal(lab.Alex.Id, (string?)lab.Fake.CallsTo(TeamsOperations.SendActivity)[0].Json!["recipient"]!["id"]);
        Assert.Equal((HttpStatusCode.BadRequest, "BadArgument"), (personal.Status, personal.Code));
    }

    [Fact]
    public async Task The_connector_posts_to_a_personal_chats_thread_through_the_reply_chain_route_and_teams_refusals_reach_the_caller()
    {
        await using var lab = await Lab.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        var connector = new TeamsConnector(new HttpClient(new TeamsRefusals { InnerHandler = lab.Fake.CreateHttpHandler() }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationClient>.Instance);
        var token = (await TeamsClientFixture.AppToken(TeamsClientFixture.Msal(lab.Fake, lab.Bot, secret: "secret-1"), cancel)).AccessToken;
        var chat = lab.Fake.AddPersonalChat(lab.Bot, lab.Alex);
        const string root = "1795386972974";
        lab.Fake.UserMessage(chat, root);
        MessageActivityInput Message(string text) => new MessageActivityInput().WithText(text);

        var byChat = await connector.SendAsync(token, lab.ServiceUrl, chat.ChatId!, Message("Working on it"), false, cancel, threadRootId: root);
        var byConversation = await connector.SendAsync(token, lab.ServiceUrl, chat.Id, Message("Second"), false, cancel, threadRootId: root);
        await connector.UpdateAsync(token, lab.ServiceUrl, chat.ChatId!, byChat!, Message("Done"), false, cancel);

        Assert.Equal([("Done", 1), ("Second", 0)], lab.Fake.ThreadActivities(chat, root).Select(x => (x.Text, x.Updates)));
        Assert.Empty(lab.Fake.Activities(chat.Id));
        Assert.EndsWith($"/v3/conversations/{Uri.EscapeDataString(chat.ChatId!)}/replyChains/{root}",
            lab.Fake.CallsTo(TeamsOperations.SendReplyChainActivity)[0].Path, StringComparison.Ordinal);
        Assert.NotNull(byConversation);
        // Teams' refusals: an unknown root, a chat that refuses threads, a targeted message, and a thread named by the conversation ID.
        var unknown = await Assert.ThrowsAsync<ConnectorRefusal>(() => connector.SendAsync(token, lab.ServiceUrl, chat.ChatId!, Message("x"), false, cancel, "1795386970000"));
        var targeted = await Assert.ThrowsAsync<ConnectorRefusal>(() => connector.SendAsync(token, lab.ServiceUrl, chat.ChatId!,
            Message("x").WithRecipient(new TeamsChannelAccount { Id = lab.Alex.Id }, isTargeted: true), true, cancel, root));
        var undecrypted = await Assert.ThrowsAsync<ConnectorRefusal>(() => connector.SendAsync(token, lab.ServiceUrl, chat.Id + ";messageid=" + root, Message("x"), false, cancel));
        chat.ThreadsRefused = true;
        var refused = await Assert.ThrowsAsync<ConnectorRefusal>(() => connector.SendAsync(token, lab.ServiceUrl, chat.ChatId!, Message("x"), false, cancel, root));
        Assert.Equal([(HttpStatusCode.NotFound, "ActivityNotFoundInConversation"), (HttpStatusCode.BadRequest, "BadArgument"), (HttpStatusCode.Forbidden, "BadArgument"),
            (HttpStatusCode.BadRequest, "BadArgument")], new[] { unknown, targeted, undecrypted, refused }.Select(x => (x.Status, x.Code)));
        Assert.Equal("Reply chains is not allowed in this thread type.", refused.Reason);
    }

    [Fact]
    public async Task Every_name_of_a_personal_chat_counts_against_its_one_request_limit()
    {
        await using var lab = await Lab.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        var chat = lab.Fake.AddPersonalChat(lab.Bot, lab.Alex);
        lab.Fake.UserMessage(chat, "1795386972974");
        lab.Fake.LimitConversations(2, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(3));
        var context = TeamsClientFixture.As(lab.Bot);

        await lab.Client.SendActivityAsync(chat.Id, new MessageActivityInput().WithText("Top"), lab.ServiceUrl, requestContext: context, cancellationToken: cancel);
#pragma warning disable ExperimentalTeamsThreading
        await lab.Client.SendReplyChainActivityAsync(chat.ChatId!, "1795386972974", new MessageActivityInput().WithText("Thread"), lab.ServiceUrl,
            requestContext: context, cancellationToken: cancel);
        var throttled = await Assert.ThrowsAsync<TeamsRefusal>(() => lab.Client.SendReplyChainActivityAsync(chat.ChatId!, "1795386972974",
            new MessageActivityInput().WithText("Again"), lab.ServiceUrl, requestContext: context, cancellationToken: cancel));
#pragma warning restore ExperimentalTeamsThreading

        Assert.Equal((HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(3)), (throttled.Status, throttled.RetryAfter));
    }

    [Fact]
    public async Task A_personal_chat_is_created_for_a_team_member_and_a_teams_channels_are_listed_through_the_generic_call()
    {
        await using var lab = await Lab.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        var team = lab.Fake.AddTeam(lab.Bot, [lab.Alex, lab.Blake], "Corfedo Lab team", "lab");
        var context = TeamsClientFixture.As(lab.Bot);

        var created = await lab.Client.CreateConversationAsync(new ConversationParameters
        {
            IsGroup = false, Bot = new ChannelAccount { Id = lab.Bot.BotId }, Members = [new ChannelAccount { Id = lab.Blake.Id }], TenantId = TenantA,
            ChannelData = new { tenant = new { id = TenantA } }
        }, lab.ServiceUrl, context, cancellationToken: cancel);
        // ApiClient and its TeamClient have only internal constructors outside the package's hosting, so the channel list goes
        // through the public BotHttpClient with a response type of our own.
        var channels = await lab.Client.BotHttpClient.SendAsync<TeamChannels>(HttpMethod.Get,
            $"{lab.ServiceUrl.ToString().TrimEnd('/')}/v3/teams/{Uri.EscapeDataString(team.Id)}/conversations",
            options: new BotRequestOptions { RequestContext = context, OperationDescription = "listing channels" }, cancellationToken: cancel);

        Assert.StartsWith("a:", created.Id);
        Assert.Equal(TeamsConversationType.Personal, lab.Fake.Conversation(created.Id!)!.Type);
        Assert.Equal([(team.Id, null), (team.Channel("lab").Id, "lab")], channels!.Conversations.Select(channel => (channel.Id, channel.Name)));
        Assert.Equal(TenantA, (string?)lab.Fake.CallsTo(TeamsOperations.CreateConversation).Single().Json!["channelData"]!["tenant"]!["id"]);
    }

    [Fact]
    public async Task Update_and_create_need_a_logger_because_the_client_logs_their_bodies_through_it()
    {
        await using var lab = await Lab.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        var chat = lab.Fake.AddPersonalChat(lab.Bot, lab.Alex);
        var withoutLogger = new ConversationClient(new HttpClient(lab.Fake.CreateHttpHandler()));
        var sent = await lab.Client.SendActivityAsync(chat.Id, new MessageActivityInput().WithText("Hello"), lab.ServiceUrl,
            requestContext: TeamsClientFixture.As(lab.Bot), cancellationToken: cancel);

        await Assert.ThrowsAsync<NullReferenceException>(() => withoutLogger.UpdateActivityAsync(chat.Id, sent!.Id!,
            new MessageActivityInput().WithText("Edited"), lab.ServiceUrl, cancellationToken: cancel));
        Assert.Empty(lab.Fake.CallsTo(TeamsOperations.UpdateActivity));
    }

    private sealed class TeamChannels
    {
        [JsonPropertyName("conversations")] public List<TeamsChannel> Conversations { get; set; } = [];
    }
}
