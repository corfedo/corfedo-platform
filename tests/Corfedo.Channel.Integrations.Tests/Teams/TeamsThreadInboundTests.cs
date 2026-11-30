using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Runs;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Channel.Integrations.Teams.Inbound;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Runtime.Execution;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Teams;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Channel.Integrations.Tests.Fixtures.RelayRuns;
using static Corfedo.Channel.Integrations.Tests.Runs.IntegrationInboundTests;

namespace Corfedo.Channel.Integrations.Tests.Teams;

/// <summary>
/// The integrations role's processing of personal chat messages where the installation answers personal chats in threads: each top-level
/// message is a conversation keyed by the chat and its root, which the replies in its thread continue. Gateway and AI API run in process and
/// Teams is its fake.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TeamsThreadInboundTests
{
    private const string Tenant = TeamsSetup.Tenant;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_top_level_message_is_a_conversation_its_thread_continues_and_threads_of_one_chat_run_side_by_side()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);

        var first = setup.Activities.PersonalMessage(chat, alex, "Where is the index built?");
        var firstRoot = (string)first["id"]!;
        var asked = await setup.ReceivedAsync(first);
        await host.ProcessAsync(asked);
        // A second top-level question starts while the first is answered.
        var second = setup.Activities.PersonalMessage(chat, alex, "Who calls the indexer?");
        await host.ProcessAsync(await setup.ReceivedAsync(second));
        // A reply in the first thread waits for its run.
        var reply = await setup.ReceivedAsync(setup.Activities.PersonalMessage(chat, alex, "And where is it loaded?", rootId: firstRoot));
        await host.ProcessAsync(reply);

        await using (var db = fixture.TenantDb())
        {
            var deliveries = await db.IntegrationDeliveries.OrderBy(x => x.CreatedAt).ToListAsync(Ct);
            Assert.Equal([(chat.ChatId!, firstRoot), (chat.ChatId!, (string)second["id"]!)], deliveries.Select(x => (x.ExternalChannelId, x.ExternalThreadId)));
            Assert.NotEqual(deliveries[0].ConversationId, deliveries[1].ConversationId);
            Assert.Equal(deliveries.Select(x => (x.ExternalChannelId, x.ExternalThreadId, x.ConversationId)),
                (await db.IntegrationConversationBindings.OrderBy(x => x.BoundAt).ToListAsync(Ct)).Select(x => (x.ExternalChannelId, x.ExternalThreadId, x.ConversationId)));
            Assert.Equal(2, await db.IntegrationSessions.CountAsync(x => x.ExternalChannelId == chat.ChatId && x.ActiveInboundId != null, Ct));
            var waiting = await db.IntegrationSessionRequests.SingleAsync(Ct);
            Assert.Equal((reply.InboundId, chat.ChatId, firstRoot), (waiting.InboundId, waiting.ExternalChannelId, waiting.ExternalThreadId));
        }

        // Once the first run ended and its session was released, the integrations process takes the reply again with its stored body, with
        // the same key, and it continues the first conversation.
        var firstRun = await RunOfAsync(fixture, asked.InboundId);
        await CompleteAsync(fixture, firstRun, AgentRunOutcome.Completed);
        await host.Services.GetRequiredService<OperationInvoker>().InvokeSystemAsync(new ReleaseIntegrationSession
        {
            Session = new() { TenantId = fixture.Tenant, InstallationId = setup.Installation.InstallationId, ChannelId = chat.ChatId!, ThreadId = firstRoot },
            InboundId = asked.InboundId
        }, Ct);
        await DeliveredAsync(fixture, reply.InboundId);
        await using var check = fixture.TenantDb();
        var continued = await check.IntegrationDeliveries.SingleAsync(x => x.InboundId == reply.InboundId, Ct);
        var firstDelivery = await check.IntegrationDeliveries.SingleAsync(x => x.InboundId == asked.InboundId, Ct);
        Assert.Equal((chat.ChatId, firstRoot, firstDelivery.ConversationId), (continued.ExternalChannelId, continued.ExternalThreadId, continued.ConversationId));
        Assert.False(await check.IntegrationSessionRequests.AnyAsync(Ct));
        // Nothing was posted: answers are the relay's.
        Assert.Empty(teams.CallsTo(TeamsOperations.SendReplyChainActivity));
    }

    [Fact]
    public async Task A_message_without_a_usable_thread_or_with_the_setting_off_keeps_the_chat_as_one_conversation()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);

        var withoutRoot = setup.Activities.PersonalMessage(chat, alex, "One");
        withoutRoot["channelData"]!.AsObject().Remove("replyChain");
        var withoutChat = setup.Activities.PersonalMessage(chat, alex, "Two");
        withoutChat["channelData"]!.AsObject().Remove("chat");
        var longRoot = setup.Activities.PersonalMessage(chat, alex, "Three");
        longRoot["channelData"]!["replyChain"]!["id"] = new string('1', IntegrationConversationIds.MaximumThreadLength + 1);
        var longChat = setup.Activities.PersonalMessage(chat, alex, "Four");
        longChat["channelData"]!["chat"]!["id"] = "19:" + new string('a', IntegrationConversationIds.MaximumChannelLength);
        var recorded = new List<RecordedInboundRequest>();
        foreach (var activity in new[] { withoutRoot, withoutChat, longRoot, longChat })
        {
            recorded.Add(await setup.ReceivedAsync(activity));
            await host.ProcessAsync(recorded[^1]);
        }
        // With the setting off, a message that names its thread is keyed by the chat as well.
        await using (var db = fixture.TenantDb())
        {
            db.TeamsInstallations.Add(new() { InstallationId = setup.Installation.InstallationId, TenantId = fixture.Tenant, PersonalChatThreads = false });
            await db.SaveChangesAsync(Ct);
        }
        recorded.Add(await setup.ReceivedAsync(setup.Activities.PersonalMessage(chat, alex, "Five")));
        await host.ProcessAsync(recorded[^1]);

        await using var check = fixture.TenantDb();
        Assert.Equal((chat.Id, ""), (await check.IntegrationDeliveries.SingleAsync(Ct)) is var delivery ? (delivery.ExternalChannelId, delivery.ExternalThreadId) : default);
        Assert.Equal(recorded[0].InboundId, delivery.InboundId);
        Assert.Equal((chat.Id, ""), (await check.IntegrationSessions.SingleAsync(Ct)) is var session ? (session.ExternalChannelId, session.ExternalThreadId) : default);
        var waiting = await check.IntegrationSessionRequests.OrderBy(x => x.ReceivedAt).ToListAsync(Ct);
        Assert.Equal(recorded.Skip(1).Select(x => x.InboundId), waiting.Select(x => x.InboundId));
        Assert.All(waiting, x => Assert.Equal((chat.Id, ""), (x.ExternalChannelId, x.ExternalThreadId)));
    }

    [Fact]
    public async Task Replies_that_start_no_run_are_posted_where_the_person_wrote_and_a_thread_prompt_is_edited_there()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        // No profile: a linked user is told so.
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, profile: null);
        var (alex, sam) = (teams.AddUser(Tenant, "Alex Tester"), teams.AddUser(Tenant, "Sam Tester"));
        await IntegrationTestData.LinkAsync(fixture, setup.Installation, fixture.Actor, alex.AadObjectId);
        var (alexChat, samChat) = (teams.AddPersonalChat(setup.Bot, alex), teams.AddPersonalChat(setup.Bot, sam));
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        var alexTop = setup.Activities.PersonalMessage(alexChat, alex, "Where is the index built?");
        await host.ProcessAsync(await setup.ReceivedAsync(alexTop));
        await host.ProcessAsync(await setup.ReceivedAsync(setup.Activities.PersonalMessage(alexChat, alex, "Hello?", rootId: (string)alexTop["id"]!)));
        var samTop = setup.Activities.PersonalMessage(samChat, sam, "hi");
        await host.ProcessAsync(await setup.ReceivedAsync(samTop));
        var samReply = await setup.ReceivedAsync(setup.Activities.PersonalMessage(samChat, sam, "hi again", rootId: (string)samTop["id"]!));
        await host.ProcessAsync(samReply);

        // A top-level message gets its reply at the top level, a thread reply in its thread; targeted messages are not used.
        Assert.Equal([TeamsInbound.NoProfileText], teams.Activities(alexChat.Id).Select(x => x.Text));
        Assert.Equal([TeamsInbound.NoProfileText], teams.ThreadActivities(alexChat, (string)alexTop["id"]!).Select(x => x.Text));
        var samPrompts = teams.Activities(samChat.Id);
        var threadPrompt = Assert.Single(teams.ThreadActivities(samChat, (string)samTop["id"]!));
        Assert.StartsWith(TeamsLinkPrompts.PromptText, Assert.Single(samPrompts).Text, StringComparison.Ordinal);
        Assert.StartsWith(TeamsLinkPrompts.PromptText, threadPrompt.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(teams.Calls, x => x.Query.Contains("isTargetedActivity", StringComparison.Ordinal));
        await using (var db = fixture.SystemDb())
        {
            var request = await db.IntegrationLinkRequests.IgnoreQueryFilters().SingleAsync(x => x.RequestId == samReply.InboundId, Ct);
            // The thread's prompt is named by the chat's ID, which its edit uses.
            Assert.Equal((samChat.ChatId, threadPrompt.Id), (request.PromptChannelId, request.PromptMessageId));
        }

        await IntegrationTestData.LinkAsync(fixture, setup.Installation, fixture.OtherActor, sam.AadObjectId);
        await runs.UpdateLinkPromptAsync(new() { TenantId = fixture.Tenant, RequestId = samReply.InboundId }, Ct);
        Assert.Equal((TeamsLinkPrompts.LinkedText, 1), (teams.Activity(threadPrompt.Id)!.Text, teams.Activity(threadPrompt.Id)!.Updates));
    }

    [Fact]
    public async Task A_reply_under_a_message_of_the_app_starts_a_conversation_bound_to_that_message()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        // A message the app wrote at the top level, such as an earlier answer of the chat.
        var access = (await host.Services.GetRequiredService<Corfedo.Channel.Integrations.Teams.Credentials.TeamsAppTokens>().ForAsync(setup.Installation.AppId, Ct))!;
        var appMessage = (await host.Services.GetRequiredService<Corfedo.Features.Integrations.Teams.Client.TeamsConnector>().SendAsync(access.Token,
            teams.ServiceUrl(Tenant), chat.Id, TeamsReplies.Message("Earlier answer"), false, Ct))!;

        await host.ProcessAsync(await setup.ReceivedAsync(setup.Activities.PersonalMessage(chat, alex, "Tell me more", rootId: appMessage)));

        await using var db = fixture.TenantDb();
        var delivery = await db.IntegrationDeliveries.SingleAsync(Ct);
        Assert.Equal((chat.ChatId, appMessage), (delivery.ExternalChannelId, delivery.ExternalThreadId));
        Assert.Single(await db.AgentRuns.ToListAsync(Ct));
    }

    [Fact]
    public async Task A_request_that_waited_in_a_thread_waits_in_the_chat_after_the_setting_was_turned_off_and_wakes_the_thread()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var (setup, alex) = await SetUpAsync(fixture, host, teams);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        var top = setup.Activities.PersonalMessage(chat, alex, "Where is the index built?");
        var root = (string)top["id"]!;
        var asked = await setup.ReceivedAsync(top);
        await host.ProcessAsync(asked);
        var (first, second) = (await setup.ReceivedAsync(setup.Activities.PersonalMessage(chat, alex, "And?", rootId: root)),
            await setup.ReceivedAsync(setup.Activities.PersonalMessage(chat, alex, "And then?", rootId: root)));
        await host.ProcessAsync(first);
        await host.ProcessAsync(second);

        await using (var db = fixture.TenantDb())
        {
            db.TeamsInstallations.Add(new() { InstallationId = setup.Installation.InstallationId, TenantId = fixture.Tenant, PersonalChatThreads = false });
            await db.SaveChangesAsync(Ct);
        }
        await CompleteAsync(fixture, await RunOfAsync(fixture, asked.InboundId), AgentRunOutcome.Completed);
        await host.Services.GetRequiredService<OperationInvoker>().InvokeSystemAsync(new ReleaseIntegrationSession
        {
            Session = new() { TenantId = fixture.Tenant, InstallationId = setup.Installation.InstallationId, ChannelId = chat.ChatId!, ThreadId = root },
            InboundId = asked.InboundId
        }, Ct);
        // The first reply is handed the thread's session, and is now keyed by the chat: it starts there and leaves the thread to the second,
        // which the integrations process takes again and which waits behind the first in the chat, keeping its place in time.
        await DeliveredAsync(fixture, first.InboundId);
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.TenantDb();
            return await db.IntegrationSessionRequests.AnyAsync(x => x.InboundId == second.InboundId && x.ExternalChannelId == chat.Id
                && x.ExternalThreadId == "", Ct);
        }, "the second reply to wait in the chat", TimeSpan.FromSeconds(30));

        await using var check = fixture.TenantDb();
        var delivery = await check.IntegrationDeliveries.SingleAsync(x => x.InboundId == first.InboundId, Ct);
        Assert.Equal((chat.Id, ""), (delivery.ExternalChannelId, delivery.ExternalThreadId));
        Assert.Equal([second.InboundId], await check.IntegrationSessionRequests.Select(x => x.InboundId).ToListAsync(Ct));
        Assert.False(await check.IntegrationSessions.AnyAsync(x => x.ExternalThreadId == root, Ct));
    }

    // Waits until the integrations process opened the request's delivery.
    private static async Task DeliveredAsync(IdentityFixture fixture, Guid inboundId) =>
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.TenantDb();
            return await db.IntegrationDeliveries.AnyAsync(x => x.InboundId == inboundId, Ct);
        }, "the request's delivery", TimeSpan.FromSeconds(30));

    private static async Task<(TeamsSetup Setup, TeamsUser Alex)> SetUpAsync(IdentityFixture fixture, IntegrationHosts host, TeamsFake teams)
    {
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, await ProfileAsync(fixture));
        var alex = teams.AddUser(Tenant, "Alex Tester");
        await IntegrationTestData.LinkAsync(fixture, setup.Installation, fixture.Actor, alex.AadObjectId);
        return (setup, alex);
    }

    private static async Task<Guid> RunOfAsync(IdentityFixture fixture, Guid inboundId)
    {
        await using var db = fixture.TenantDb();
        return await db.IntegrationDeliveries.Where(x => x.InboundId == inboundId).Select(x => x.RunId).SingleAsync(Ct);
    }
}
