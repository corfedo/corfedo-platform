using System.Text.Json.Nodes;
using Corfedo.Channel.Integrations.Runs;
using Corfedo.Channel.Integrations.Teams.Inbound;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Teams;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Channel.Integrations.Tests.Runs.IntegrationInboundTests;

namespace Corfedo.Channel.Integrations.Tests.Teams;

/// <summary>The integrations role's processing of recorded Teams activities, with Gateway and AI API in process and Teams as its fake.</summary>
[Trait("Category", "Integration")]
public sealed class TeamsInboundTests
{
    private const string Tenant = TeamsSetup.Tenant;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Linked_users_questions_start_runs_in_personal_chats_copilot_and_channel_threads_and_each_opens_its_delivery()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        // Channel mode Off answers personal chats and Copilot conversations only.
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, await ProfileAsync(fixture), personalChatThreads: false);
        var alex = teams.AddUser(Tenant, "Alex Tester");
        await IntegrationTestData.LinkAsync(fixture, setup.Installation, fixture.Actor, alex.AadObjectId);
        var personal = teams.AddPersonalChat(setup.Bot, alex);
        var copilot = teams.AddGroupChat(setup.Bot, [alex], copilot: true);
        var group = teams.AddGroupChat(setup.Bot, [alex, teams.AddUser(Tenant, "Sam Tester")]);

        var question = await setup.ReceivedAsync(setup.Activities.PersonalMessage(personal, alex, "Where is the index built?"));
        await host.ProcessAsync(question);
        // A repeated delivery of the record starts nothing more.
        await host.ProcessAsync(question);
        await host.ProcessAsync(await setup.ReceivedAsync(setup.Activities.CopilotMessage(copilot, alex, "Who calls the indexer?")));
        var mention = await setup.ReceivedAsync(setup.Activities.GroupChatMention(group, alex, "And the shards?"));
        await host.ProcessAsync(mention);

        await using var db = fixture.TenantDb();
        var started = await db.AgentRuns.OrderBy(x => x.CreatedAt).ToListAsync(Ct);
        Assert.Equal(2, started.Count);
        Assert.All(started, run => Assert.Equal((AgentRunOrigin.Integration, setup.Installation.InstallationId, "teams", fixture.Actor),
            (run.Origin, run.CredentialReference, run.ClientName, run.EffectiveActorId)));
        var asked = await db.ConversationMessages.ToDictionaryAsync(x => x.MessageId, Ct);
        Assert.Equal(["Where is the index built?", "Who calls the indexer?"], started.Select(x => asked[x.MessageId].Text));
        Assert.Equal(question.InboundId, asked[started[0].MessageId].ClientMessageId);
        // A Teams conversation has no thread of its own: sessions, bindings and deliveries are keyed by the conversation with an empty thread.
        var deliveries = await (from delivery in db.IntegrationDeliveries join teamsDelivery in db.TeamsDeliveries on delivery.RunId equals teamsDelivery.RunId
                                orderby delivery.CreatedAt select new { delivery, teamsDelivery }).ToListAsync(Ct);
        Assert.Equal([(personal.Id, "", TeamsConversationKind.Personal), (copilot.Id, "", TeamsConversationKind.Copilot)],
            deliveries.Select(x => (x.delivery.ExternalChannelId, x.delivery.ExternalThreadId, x.teamsDelivery.Kind)));
        Assert.All(deliveries, x => Assert.Equal((alex.Id, teams.ServiceUrl(Tenant).AbsoluteUri, (string?)null, IntegrationDeliveryState.Open),
            (x.teamsDelivery.RecipientUserId, x.teamsDelivery.ServiceUrl, x.teamsDelivery.TeamId, x.delivery.State)));
        Assert.Equal([(personal.Id, ""), (copilot.Id, "")],
            (await db.IntegrationConversationBindings.OrderBy(x => x.BoundAt).ToListAsync(Ct)).Select(x => (x.ExternalChannelId, x.ExternalThreadId)));
        Assert.Equal(2, await db.IntegrationSessions.CountAsync(x => x.ExternalThreadId == "" && x.ActiveInboundId != null, Ct));
        // The group chat is not answered in mode Off: its requester alone is told, by a targeted message.
        var refusal = Assert.Single(teams.Activities(group.Id));
        Assert.Equal((TeamsInbound.DirectMessagesOnlyText, alex.Id), (refusal.Text, refusal.TargetedTo));
        Assert.Equal(IntegrationReplyReason.DirectMessagesOnly, (await db.IntegrationInboundReplies.IgnoreQueryFilters().SingleAsync(x => x.InboundId == mention.InboundId, Ct)).Reason);
        Assert.Empty(teams.Activities(personal.Id));
        // A started run sends no typing activity: the relay's stream is the requester's sign that the question arrived.
        Assert.DoesNotContain(teams.CallsTo(TeamsOperations.SendActivity), x => x.Json?["type"]?.GetValue<string>() == "typing");
    }

    [Fact]
    public async Task Channel_mentions_are_answered_in_selected_channels_and_group_chats_only_when_every_conversation_is()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var alex = teams.AddUser(Tenant, "Alex Tester");
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, await ProfileAsync(fixture));
        var team = teams.AddTeam(setup.Bot, [alex], "Platform", "Build", "Ops");
        var group = teams.AddGroupChat(setup.Bot, [alex]);
        await ChangeInstallationAsync(fixture, host, setup.Installation, x =>
        {
            x.ChannelMode = IntegrationChannelMode.Selected;
            x.Channels = [new InstallationChannel { Id = team.Channel("Build").Id, Name = "Platform / Build" }];
        });
        await IntegrationTestData.LinkAsync(fixture, setup.Installation, fixture.Actor, alex.AadObjectId);

        var selected = setup.Activities.ChannelMention(team.Channel("Build"), alex, "Where is the index built?");
        var other = setup.Activities.ChannelMention(team.Channel("Ops"), alex, "Where is the index built?");
        var chat = setup.Activities.GroupChatMention(group, alex, "Where is the index built?");
        foreach (var activity in new[] { selected, other, chat }) await host.ProcessAsync(await setup.ReceivedAsync(activity));

        await using (var db = fixture.TenantDb())
        {
            var delivery = await db.IntegrationDeliveries.SingleAsync(Ct);
            Assert.Equal(Thread(selected), delivery.ExternalChannelId);
            Assert.Equal((TeamsConversationKind.Channel, team.Id), (await db.TeamsDeliveries.SingleAsync(Ct)) is var d ? (d.Kind, d.TeamId) : default);
            Assert.Equal([IntegrationReplyReason.ChannelNotSelected, IntegrationReplyReason.ChannelNotSelected],
                await db.IntegrationInboundReplies.Select(x => x.Reason).ToListAsync(Ct));
        }
        Assert.Equal([(TeamsInbound.OtherChannelText, alex.Id)], teams.Activities(Thread(other)).Select(x => (x.Text, x.TargetedTo)));
        Assert.Equal([(TeamsInbound.GroupChatText, alex.Id)], teams.Activities(group.Id).Select(x => (x.Text, x.TargetedTo)));
        Assert.Empty(teams.Activities(Thread(selected)));

        // Mode All answers the group chat and the other channel too.
        await ChangeInstallationAsync(fixture, host, setup.Installation, x => x.ChannelMode = IntegrationChannelMode.All);
        await host.ProcessAsync(await setup.ReceivedAsync(setup.Activities.ChannelMention(team.Channel("Ops"), alex, "And the shards?")));
        await host.ProcessAsync(await setup.ReceivedAsync(setup.Activities.GroupChatMention(group, alex, "And the shards?")));
        await using var check = fixture.TenantDb();
        Assert.Equal(3, await check.AgentRuns.CountAsync(Ct));
        var question = await check.ConversationMessages.OrderByDescending(x => x.CreatedAt).Select(x => x.Text).FirstAsync(Ct);
        Assert.Equal("And the shards?", question);
        Assert.DoesNotContain(teams.CallsTo(TeamsOperations.SendActivity), x => x.Json?["type"]?.GetValue<string>() == "typing");
    }

    [Fact]
    public async Task Two_users_in_one_channel_thread_wait_for_each_other_and_a_new_thread_is_its_own_conversation()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, await ProfileAsync(fixture), IntegrationChannelMode.All);
        var (alex, sam) = (teams.AddUser(Tenant, "Alex Tester"), teams.AddUser(Tenant, "Sam Tester"));
        var team = teams.AddTeam(setup.Bot, [alex, sam], "Platform");
        await IntegrationTestData.LinkAsync(fixture, setup.Installation, fixture.Actor, alex.AadObjectId);
        await IntegrationTestData.LinkAsync(fixture, setup.Installation, fixture.OtherActor, sam.AadObjectId);

        var root = setup.Activities.ChannelMention(team.General, alex, "Where is the index built?");
        await host.ProcessAsync(await setup.ReceivedAsync(root));
        var reply = await setup.ReceivedAsync(setup.Activities.ChannelMention(team.General, sam, "And the shards?", rootId: (string)root["id"]!));
        await host.ProcessAsync(reply);
        await host.ProcessAsync(await setup.ReceivedAsync(setup.Activities.ChannelMention(team.General, sam, "Who calls the indexer?")));

        await using var db = fixture.SystemDb();
        var started = await db.AgentRuns.IgnoreQueryFilters().OrderBy(x => x.CreatedAt).ToListAsync(Ct);
        Assert.Equal([fixture.Actor, fixture.OtherActor], started.Select(x => x.EffectiveActorId));
        Assert.Equal([reply.InboundId], await db.IntegrationSessionRequests.IgnoreQueryFilters().Select(x => x.InboundId).ToListAsync(Ct));
        Assert.NotEqual(started[0].ConversationId, started[1].ConversationId);
    }

    [Fact]
    public async Task An_activity_from_an_entra_tenant_without_an_installation_of_the_app_starts_no_work_and_gets_no_reply()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, await ProfileAsync(fixture), IntegrationChannelMode.All);
        var eve = teams.AddUser(Guid.NewGuid().ToString("D"), "Eve Tester");

        await host.ProcessAsync(await setup.ReceivedAsync(setup.Activities.PersonalMessage(teams.AddPersonalChat(setup.Bot, eve), eve, "Where is the index built?")));

        Assert.Empty(teams.CallsTo(TeamsOperations.SendActivity));
        Assert.Empty(teams.CallsTo(TeamsOperations.CreateConversation));
        await using var db = fixture.SystemDb();
        Assert.False(await db.AgentRuns.IgnoreQueryFilters().AnyAsync(Ct));
        Assert.False(await db.IntegrationLinkRequests.IgnoreQueryFilters().AnyAsync(Ct));
        Assert.False(await db.IntegrationInboundReplies.IgnoreQueryFilters().AnyAsync(Ct));
    }

    [Fact]
    public async Task An_unlinked_user_gets_one_link_prompt_that_is_edited_once_linked_or_expired_and_a_guest_gets_nothing()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, await ProfileAsync(fixture), IntegrationChannelMode.All);
        var (alex, sam) = (teams.AddUser(Tenant, "Alex Tester"), teams.AddUser(Tenant, "Sam Tester"));
        var group = teams.AddGroupChat(setup.Bot, [alex, sam]);
        var personal = teams.AddPersonalChat(setup.Bot, sam);
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        var mention = await setup.ReceivedAsync(setup.Activities.GroupChatMention(group, alex, "Where is the index built?"));
        await host.ProcessAsync(mention);
        await host.ProcessAsync(mention);
        var direct = await setup.ReceivedAsync(setup.Activities.PersonalMessage(personal, sam, "hi"));
        await host.ProcessAsync(direct);
        // A sender without an Entra object ID cannot be linked and is not answered.
        var guest = setup.Activities.GroupChatMention(group, sam, "hi");
        guest["from"]!.AsObject().Remove("aadObjectId");
        var unlinkable = await setup.ReceivedAsync(guest);
        await host.ProcessAsync(unlinkable);

        // The group chat's prompt is a targeted message to its requester; the personal chat's is sent in place.
        var groupPrompt = Assert.Single(teams.Activities(group.Id));
        var directPrompt = Assert.Single(teams.Activities(personal.Id));
        Assert.Equal((alex.Id, (string?)null), (groupPrompt.TargetedTo, directPrompt.TargetedTo));
        Assert.Equal($"{TeamsLinkPrompts.PromptText}\n\n[{TeamsLinkPrompts.LinkButton}](https://tenant-a.corfedo.test/link/{mention.InboundId:D})", groupPrompt.Text);
        await using (var db = fixture.SystemDb())
        {
            var requests = await db.IntegrationLinkRequests.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(x => x.RequestId, Ct);
            Assert.Equal(new[] { direct.InboundId, mention.InboundId }.Order(), requests.Keys.Order());
            Assert.Equal((alex.AadObjectId, "Alex Tester", group.Id, groupPrompt.Id),
                (requests[mention.InboundId].ExternalUserId, requests[mention.InboundId].ExternalDisplayName, requests[mention.InboundId].PromptChannelId,
                    requests[mention.InboundId].PromptMessageId));
            var prompts = await db.TeamsLinkPrompts.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(x => x.RequestId, Ct);
            Assert.Equal((true, false), (prompts[mention.InboundId].Targeted, prompts[direct.InboundId].Targeted));
            Assert.All(prompts.Values, x => Assert.Equal(teams.ServiceUrl(Tenant).AbsoluteUri, x.ServiceUrl));
            Assert.Equal(IntegrationUnansweredReason.CannotPost, (await db.IntegrationInboundUnanswered.IgnoreQueryFilters().SingleAsync(Ct)).Reason);
            Assert.Equal(unlinkable.InboundId, (await db.IntegrationInboundUnanswered.IgnoreQueryFilters().SingleAsync(Ct)).InboundId);
            Assert.False(await db.AgentRuns.IgnoreQueryFilters().AnyAsync(Ct));
        }

        // Alex links; Sam's request expires unused. The targeted prompt is edited as a targeted message.
        await IntegrationTestData.LinkAsync(fixture, setup.Installation, fixture.Actor, alex.AadObjectId);
        await runs.UpdateLinkPromptAsync(new() { TenantId = fixture.Tenant, RequestId = mention.InboundId }, Ct);
        await runs.UpdateLinkPromptAsync(new() { TenantId = fixture.Tenant, RequestId = direct.InboundId }, Ct);

        Assert.Equal((TeamsLinkPrompts.LinkedText, 1), (teams.Activity(groupPrompt.Id)!.Text, teams.Activity(groupPrompt.Id)!.Updates));
        Assert.Equal((TeamsLinkPrompts.ExpiredText, 1), (teams.Activity(directPrompt.Id)!.Text, teams.Activity(directPrompt.Id)!.Updates));
        Assert.Equal(["?isTargetedActivity=true", ""], teams.CallsTo(TeamsOperations.UpdateActivity).Select(x => x.Query));
    }

    [Fact]
    public async Task A_refused_targeted_reply_goes_to_the_requesters_personal_chat_with_a_public_pointer_unless_they_blocked_the_app()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, await ProfileAsync(fixture), IntegrationChannelMode.Selected);
        var (alex, sam) = (teams.AddUser(Tenant, "Alex Tester"), teams.AddUser(Tenant, "Sam Tester"));
        var group = teams.AddGroupChat(setup.Bot, [alex, sam]);

        teams.Inject(TeamsOperations.SendActivity, TeamsFault.Error(400, "BadArgument", "Targeted activities are not supported."));
        var fallback = await setup.ReceivedAsync(setup.Activities.GroupChatMention(group, alex, "Where is the index built?"));
        await host.ProcessAsync(fallback);
        // Sam never opened the app and removed it: the fallback to a personal chat is blocked.
        teams.BlockBot(sam, setup.Bot);
        teams.Inject(TeamsOperations.SendActivity, TeamsFault.Error(400, "BadArgument", "Targeted activities are not supported."));
        var blocked = await setup.ReceivedAsync(setup.Activities.GroupChatMention(group, sam, "Where is the index built?"));
        await host.ProcessAsync(blocked);

        // The fake returns the personal chat it created for the fallback.
        var alexChat = teams.AddPersonalChat(setup.Bot, alex);
        Assert.Equal(2, teams.CallsTo(TeamsOperations.CreateConversation).Count);
        Assert.Equal([TeamsInbound.GroupChatText], teams.Activities(alexChat.Id).Select(x => x.Text));
        Assert.Equal([(string.Format(TeamsReplies.PointerText, "Alex Tester"), (string?)null), (string.Format(TeamsReplies.BlockedText, "Sam Tester"), null)],
            teams.Activities(group.Id).Select(x => (x.Text, x.TargetedTo)));
        await using var db = fixture.SystemDb();
        Assert.Equal(IntegrationReplyReason.ChannelNotSelected, (await db.IntegrationInboundReplies.IgnoreQueryFilters().SingleAsync(Ct)).Reason);
        Assert.Equal(fallback.InboundId, (await db.IntegrationInboundReplies.IgnoreQueryFilters().SingleAsync(Ct)).InboundId);
        Assert.Equal(new Dictionary<Guid, IntegrationUnansweredReason> { [blocked.InboundId] = IntegrationUnansweredReason.CannotPost }, await UnansweredAsync(fixture));
    }

    [Fact]
    public async Task Removal_from_a_team_or_group_chat_withdraws_its_open_deliveries_and_later_questions_there_get_no_reply()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, await ProfileAsync(fixture), IntegrationChannelMode.All);
        var (alex, sam) = (teams.AddUser(Tenant, "Alex Tester"), teams.AddUser(Tenant, "Sam Tester"));
        var team = teams.AddTeam(setup.Bot, [alex, sam], "Platform", "Build");
        var group = teams.AddGroupChat(setup.Bot, [alex, sam]);
        var personal = teams.AddPersonalChat(setup.Bot, alex);
        await IntegrationTestData.LinkAsync(fixture, setup.Installation, fixture.Actor, alex.AadObjectId);
        await host.ProcessAsync(await setup.ReceivedAsync(setup.Activities.InstallationUpdate(team.General, alex, "add")));
        await host.ProcessAsync(await setup.ReceivedAsync(setup.Activities.InstallationUpdate(group, alex, "add")));
        foreach (var question in new[]
        {
            setup.Activities.ChannelMention(team.Channel("Build"), alex, "Where is the index built?"),
            setup.Activities.GroupChatMention(group, alex, "Where is the index built?"), setup.Activities.PersonalMessage(personal, alex, "Where is the index built?")
        })
            await host.ProcessAsync(await setup.ReceivedAsync(question));

        teams.RemoveBot(setup.Bot, team.General);
        await host.ProcessAsync(await setup.ReceivedAsync(setup.Activities.InstallationUpdate(team.General, alex, "remove")));
        teams.RemoveBot(setup.Bot, group);
        await host.ProcessAsync(await setup.ReceivedAsync(setup.Activities.ConversationUpdate(group, alex, removed: [setup.Bot.BotId])));

        await using (var db = fixture.SystemDb())
        {
            var deliveries = await (from delivery in db.IntegrationDeliveries.IgnoreQueryFilters()
                                    join teamsDelivery in db.TeamsDeliveries.IgnoreQueryFilters() on delivery.RunId equals teamsDelivery.RunId
                                    select new { teamsDelivery.Kind, delivery.WithdrawnAt }).ToDictionaryAsync(x => x.Kind, Ct);
            Assert.NotNull(deliveries[TeamsConversationKind.Channel].WithdrawnAt);
            Assert.NotNull(deliveries[TeamsConversationKind.GroupChat].WithdrawnAt);
            Assert.Null(deliveries[TeamsConversationKind.Personal].WithdrawnAt);
            Assert.Equal([(group.Id, TeamsMembershipKind.GroupChat), (team.Id, TeamsMembershipKind.Team)],
                (await db.TeamsConversations.IgnoreQueryFilters().Where(x => x.RemovedAt != null).OrderBy(x => x.Kind).ToListAsync(Ct))
                    .Select(x => (x.ConversationId, x.Kind)));
        }

        var calls = teams.Calls.Count;
        var later = await setup.ReceivedAsync(setup.Activities.ChannelMention(team.General, sam, "Where is the index built?"));
        await host.ProcessAsync(later);
        var chat = await setup.ReceivedAsync(setup.Activities.GroupChatMention(group, sam, "Where is the index built?"));
        await host.ProcessAsync(chat);
        Assert.Equal(calls, teams.Calls.Count);
        Assert.Equal(new Dictionary<Guid, IntegrationUnansweredReason>
            { [later.InboundId] = IntegrationUnansweredReason.CannotPost, [chat.InboundId] = IntegrationUnansweredReason.CannotPost }, await UnansweredAsync(fixture));

        // Adding the agent again answers there again.
        teams.RemoveBot(setup.Bot, team.General);
        await host.ProcessAsync(await setup.ReceivedAsync(setup.Activities.InstallationUpdate(team.General, alex, "add")));
        await using var check = fixture.SystemDb();
        Assert.Null((await check.TeamsConversations.IgnoreQueryFilters().SingleAsync(x => x.ConversationId == team.Id, Ct)).RemovedAt);
    }

    [Fact]
    public async Task A_refusal_saying_the_agent_left_the_conversation_records_it_removed()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, await ProfileAsync(fixture));
        var alex = teams.AddUser(Tenant, "Alex Tester");
        var team = teams.AddTeam(setup.Bot, [alex], "Platform");
        teams.RemoveBot(setup.Bot, team.General);

        var question = await setup.ReceivedAsync(setup.Activities.ChannelMention(team.General, alex, "Where is the index built?"));
        await host.ProcessAsync(question);

        await using var db = fixture.SystemDb();
        var removed = await db.TeamsConversations.IgnoreQueryFilters().SingleAsync(Ct);
        Assert.Equal((team.Id, TeamsMembershipKind.Team), (removed.ConversationId, removed.Kind));
        Assert.NotNull(removed.RemovedAt);
        Assert.Equal(new Dictionary<Guid, IntegrationUnansweredReason> { [question.InboundId] = IntegrationUnansweredReason.CannotPost }, await UnansweredAsync(fixture));
    }

    [Fact]
    public async Task Each_app_token_request_is_recorded_on_the_tenant_apps_check_record()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, profile: null);
        var alex = teams.AddUser(Tenant, "Alex Tester");
        var personal = teams.AddPersonalChat(setup.Bot, alex);
        await IntegrationTestData.LinkAsync(fixture, setup.Installation, fixture.Actor, alex.AadObjectId);

        // The secret was removed in Entra: the token request fails, and the request fails to be retried.
        teams.RemoveSecret(setup.Bot, TeamsSetup.Secret);
        var question = await setup.ReceivedAsync(setup.Activities.PersonalMessage(personal, alex, "Where is the index built?"));
        await Assert.ThrowsAsync<Corfedo.Features.Integrations.Teams.Client.TeamsEntraFailure>(() => host.ProcessAsync(question));
        await using (var db = fixture.SystemDb())
        {
            var check = await db.IntegrationAppChecks.IgnoreQueryFilters().AsNoTracking().SingleAsync(Ct);
            Assert.Equal((setup.Installation.AppId, setup.CredentialId, "AADSTS7000215", (DateTimeOffset?)null),
                (check.AppId, check.CredentialId, check.FailureCode, check.SucceededAt));
        }

        teams.AddSecret(setup.Bot, TeamsSetup.Secret);
        await host.ProcessAsync(question);
        // No profile is chosen: the requester is told so, with the app's token.
        Assert.Equal([TeamsInbound.NoProfileText], teams.Activities(personal.Id).Select(x => x.Text));
        Assert.Single(teams.CallsTo(TeamsOperations.Token).Where(x => x.Body.Contains("client_credentials", StringComparison.Ordinal)).Skip(1));
        await using var after = fixture.SystemDb();
        var succeeded = await after.IntegrationAppChecks.IgnoreQueryFilters().AsNoTracking().SingleAsync(Ct);
        Assert.NotNull(succeeded.SucceededAt);
        Assert.Equal(IntegrationReplyReason.NoProfile, (await after.IntegrationInboundReplies.IgnoreQueryFilters().SingleAsync(Ct)).Reason);
    }

    private static string Thread(JsonObject activity) => (string)activity["conversation"]!["id"]!;
}
