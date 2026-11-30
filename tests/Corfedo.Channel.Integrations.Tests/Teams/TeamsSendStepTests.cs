using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Runs;
using Corfedo.Channel.Integrations.Sends;
using Corfedo.Channel.Integrations.Teams.Inbound;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Teams;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Integrations.Tests.Teams;

/// <summary>
/// The delivery of the messages an inbound Teams request sends (<see cref="SendSteps"/>): a private reply at least once, its public pointer
/// and the message that the request could not be answered at most once.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TeamsSendStepTests
{
    private const string Tenant = TeamsSetup.Tenant;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_pointer_teams_throttles_once_is_sent_again_in_place_and_its_reply_is_sent_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var (setup, alex, group, mention) = await GroupMentionAsync(fixture, host, teams);
        RefuseTargetedReply(teams, pointer: TeamsFault.Throttled(TimeSpan.FromSeconds(1)));

        await host.ProcessAsync(mention);

        // The sends are the refused targeted reply, the reply in the 1:1 chat, the throttled pointer and the pointer.
        Assert.Equal(4, teams.CallsTo(TeamsOperations.SendActivity).Count);
        Assert.Equal([TeamsInbound.GroupChatText], teams.Activities(teams.AddPersonalChat(setup.Bot, alex).Id).Select(x => x.Text));
        Assert.Equal([string.Format(TeamsReplies.PointerText, "Alex Tester")], teams.Activities(group.Id).Select(x => x.Text));
        Assert.Equal([mention.InboundId], await RepliedAsync(fixture));
        Assert.Equal([(mention.InboundId, SendSteps.ReplyPointer)], await setup.SendClaimsAsync());

        // The request processed again finds its reply recorded and sends nothing.
        await host.ProcessAsync(mention);
        Assert.Equal(4, teams.CallsTo(TeamsOperations.SendActivity).Count);
    }

    // Teams asks for a pause of one second each time and is tried three times; a pause over five seconds is not waited for.
    [Theory]
    [InlineData(1, 3)]
    [InlineData(6, 1)]
    public async Task A_pointer_teams_keeps_throttling_or_delays_too_long_is_dropped_and_the_attempt_does_not_fail(int retryAfterSeconds, int pointerCalls)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var (setup, alex, group, mention) = await GroupMentionAsync(fixture, host, teams);
        var throttled = TeamsFault.Throttled(TimeSpan.FromSeconds(retryAfterSeconds));
        RefuseTargetedReply(teams, throttled, throttled, throttled);

        await host.ProcessAsync(mention);

        Assert.Equal(2 + pointerCalls, teams.CallsTo(TeamsOperations.SendActivity).Count);
        Assert.Equal([TeamsInbound.GroupChatText], teams.Activities(teams.AddPersonalChat(setup.Bot, alex).Id).Select(x => x.Text));
        Assert.Empty(teams.Activities(group.Id));
        Assert.Equal([mention.InboundId], await RepliedAsync(fixture));
        Assert.Empty(await setup.SendClaimsAsync());
    }

    [Fact]
    public async Task The_message_that_a_request_could_not_be_answered_is_sent_once_per_request()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var (setup, chat, question) = await PersonalQuestionAsync(fixture, host, teams);
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        await runs.FailedAsync(question, new InvalidOperationException("Processing gave up."), Ct);
        await runs.FailedAsync(question, new InvalidOperationException("Processing gave up."), Ct);

        Assert.Equal([TeamsInbound.FailedText], teams.Activities(chat.Id).Select(x => x.Text));
        Assert.Single(teams.CallsTo(TeamsOperations.SendActivity));
        Assert.Equal([(question.InboundId, SendSteps.Failed)], await setup.SendClaimsAsync());
    }

    [Fact]
    public async Task The_message_that_a_request_could_not_be_answered_is_not_sent_again_after_its_response_never_arrived()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var (setup, _, question) = await PersonalQuestionAsync(fixture, host, teams);
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        teams.Inject(TeamsOperations.SendActivity, TeamsFault.DropResponse);
        await runs.FailedAsync(question, new InvalidOperationException("Processing gave up."), Ct);
        await runs.FailedAsync(question, new InvalidOperationException("Processing gave up."), Ct);

        Assert.Single(teams.CallsTo(TeamsOperations.SendActivity));
        Assert.Equal([(question.InboundId, SendSteps.Failed)], await setup.SendClaimsAsync());
    }

    [Fact]
    public async Task The_message_that_a_request_could_not_be_answered_is_sent_by_a_later_call_after_teams_refused_it()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var (setup, chat, question) = await PersonalQuestionAsync(fixture, host, teams);
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        // Teams answers that it did not take the message, which removes the claim.
        teams.Inject(TeamsOperations.SendActivity, TeamsFault.Error(403, "Forbidden", "The message was not accepted."));
        await runs.FailedAsync(question, new InvalidOperationException("Processing gave up."), Ct);
        Assert.Empty(teams.Activities(chat.Id));
        Assert.Empty(await setup.SendClaimsAsync());

        await runs.FailedAsync(question, new InvalidOperationException("Processing gave up."), Ct);
        Assert.Equal([TeamsInbound.FailedText], teams.Activities(chat.Id).Select(x => x.Text));
        Assert.Equal([(question.InboundId, SendSteps.Failed)], await setup.SendClaimsAsync());
    }

    [Fact]
    public async Task A_private_reply_whose_response_never_arrives_fails_its_attempt_and_the_next_attempt_sends_and_records_it()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var (_, alex, group, mention) = await GroupMentionAsync(fixture, host, teams);

        // Teams takes the targeted reply and its response is lost: the attempt fails before the reply's record.
        teams.Inject(TeamsOperations.SendActivity, TeamsFault.DropResponse);
        await Assert.ThrowsAsync<HttpRequestException>(() => host.ProcessAsync(mention));
        Assert.Empty(await RepliedAsync(fixture));

        await host.ProcessAsync(mention);
        Assert.Equal([(TeamsInbound.GroupChatText, alex.Id), (TeamsInbound.GroupChatText, alex.Id)], teams.Activities(group.Id).Select(x => (x.Text, x.TargetedTo)));
        Assert.Equal([mention.InboundId], await RepliedAsync(fixture));
    }

    [Fact]
    public async Task A_private_reply_and_its_record_outlast_the_cancellation_of_their_attempt()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var (_, _, group, mention) = await GroupMentionAsync(fixture, host, teams);

        teams.Inject(TeamsOperations.SendActivity, TeamsFault.Delay(TimeSpan.FromSeconds(2)));
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var lease = await InboundProcessing.ClaimAsync(host, mention);
        var processing = host.Services.GetRequiredService<IntegrationRuns>().ProcessAsync(mention, lease, attempt.Token);
        // The fake records the send as it arrives and holds it for the delay, so the attempt is cancelled before Teams answers.
        await teams.WaitUntilAsync(() => teams.CallsTo(TeamsOperations.SendActivity).Count == 1);
        await attempt.CancelAsync();
        Assert.Empty(teams.Activities(group.Id));

        Assert.False(await processing);
        Assert.Equal([TeamsInbound.GroupChatText], teams.Activities(group.Id).Select(x => x.Text));
        Assert.Equal([mention.InboundId], await RepliedAsync(fixture));
    }

    // Alex's mention in a group chat of an installation that answers only in selected channels: Alex is told so in a private reply.
    private static async Task<(TeamsSetup Setup, TeamsUser Alex, TeamsFakeConversation Group, RecordedInboundRequest Mention)> GroupMentionAsync(
        IdentityFixture fixture, IntegrationHosts host, TeamsFake teams)
    {
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, profile: null, IntegrationChannelMode.Selected);
        var alex = teams.AddUser(Tenant, "Alex Tester");
        var group = teams.AddGroupChat(setup.Bot, [alex, teams.AddUser(Tenant, "Sam Tester")]);
        return (setup, alex, group, await setup.ReceivedAsync(setup.Activities.GroupChatMention(group, alex, "Where is the index built?")));
    }

    // Alex's question at the top level of a personal chat, where the message that it could not be answered is sent in place.
    private static async Task<(TeamsSetup Setup, TeamsFakeConversation Chat, RecordedInboundRequest Question)> PersonalQuestionAsync(
        IdentityFixture fixture, IntegrationHosts host, TeamsFake teams)
    {
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, profile: null, personalChatThreads: false);
        var alex = teams.AddUser(Tenant, "Alex Tester");
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        return (setup, chat, await setup.ReceivedAsync(setup.Activities.PersonalMessage(chat, alex, "Where is the index built?")));
    }

    // Faults apply to the sends in their order: Teams refuses the targeted reply, takes the reply in the 1:1 chat, and answers the sends of
    // the pointer with the given faults.
    private static void RefuseTargetedReply(TeamsFake teams, params TeamsFault[] pointer)
    {
        teams.Inject(TeamsOperations.SendActivity, TeamsFault.Error(400, "BadArgument", "Targeted activities are not supported."));
        teams.Inject(TeamsOperations.SendActivity, TeamsFault.Delay(TimeSpan.Zero));
        foreach (var fault in pointer) teams.Inject(TeamsOperations.SendActivity, fault);
    }

    private static async Task<List<Guid>> RepliedAsync(IdentityFixture fixture)
    {
        await using var db = fixture.TenantDb();
        return await db.IntegrationInboundReplies.Select(x => x.InboundId).ToListAsync(Ct);
    }
}
