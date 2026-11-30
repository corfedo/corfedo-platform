using Corfedo.Channel.Integrations.Links;
using Corfedo.Channel.Integrations.Runs;
using Corfedo.Channel.Integrations.Sends;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Teams;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Channel.Integrations.Tests.Runs.IntegrationInboundTests;

namespace Corfedo.Channel.Integrations.Tests.Teams;

/// <summary>
/// A removed Teams link is noticed in its person's 1:1 chat with the app, at the address its link recorded from their link prompt, at most
/// once per removal.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TeamsUnlinkNoticeTests
{
    private const string Tenant = TeamsSetup.Tenant;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_removed_link_is_noticed_in_the_persons_personal_chat_at_the_address_recorded_when_they_linked()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, await ProfileAsync(fixture), Data.Entities.Integrations.IntegrationChannelMode.All);
        var (alex, sam) = (teams.AddUser(Tenant, "Alex Tester"), teams.AddUser(Tenant, "Sam Tester"));
        var group = teams.AddGroupChat(setup.Bot, [alex, sam]);
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        // Alex is prompted in a group chat; the prompt records Alex's Teams user ID, which the link copies into Alex's address.
        var mention = await setup.ReceivedAsync(setup.Activities.GroupChatMention(group, alex, "Where is the index built?"));
        await host.ProcessAsync(mention);
        var link = await IntegrationTestData.LinkAsync(fixture, setup.Installation, fixture.Actor, alex.AadObjectId);
        await using (var db = fixture.TenantDb())
        {
            var prompt = await db.TeamsLinkPrompts.SingleAsync(Ct);
            Assert.Equal((alex.Id, teams.ServiceUrl(Tenant).AbsoluteUri), (prompt.UserId, prompt.ServiceUrl));
            db.TeamsUserAddresses.Add(new()
            {
                TenantId = fixture.Tenant, InstallationId = setup.Installation.InstallationId, ExternalUserId = alex.AadObjectId, UserId = prompt.UserId,
                ServiceUrl = prompt.ServiceUrl, RecordedAt = link.CreatedAt
            });
            await db.SaveChangesAsync(Ct);
        }

        // An administrator's removal reaches the integrations role as an event, and the notice is the first message of Alex's 1:1 chat.
        await host.Invoker.InvokeAsync(new RemoveInstallationAccountLinkRequest { InstallationId = setup.Installation.InstallationId, LinkId = link.LinkId },
            new TrustedInvocation(AccessTransport.TestSender(), fixture.Authority), Ct);
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        await teams.WaitUntilAsync(() => teams.Activities(chat.Id).Count == 1);
        Assert.Equal(UnlinkNotices.AdministratorText, teams.Activities(chat.Id)[0].Text);

        // A person linked again gets none; Sam, who never linked, has no address and gets none either.
        await IntegrationTestData.LinkAsync(fixture, setup.Installation, fixture.Actor, alex.AadObjectId);
        await runs.NotifyUnlinkedAsync(Unlinked(setup, alex, IntegrationUnlinkCause.Person), Ct);
        await runs.NotifyUnlinkedAsync(Unlinked(setup, sam, IntegrationUnlinkCause.Person), Ct);
        await using (var db = fixture.TenantDb()) await db.IntegrationAccountLinks.ExecuteDeleteAsync(Ct);
        await runs.NotifyUnlinkedAsync(Unlinked(setup, alex, IntegrationUnlinkCause.MembershipEnded), Ct);
        Assert.Equal([UnlinkNotices.AdministratorText, UnlinkNotices.MembershipText], teams.Activities(chat.Id).Select(x => x.Text));
        Assert.Empty(teams.Activities(teams.AddPersonalChat(setup.Bot, sam).Id));

        // Teams throttling the notice is thrown as the destination being unavailable, for the subscription's backoff; a refusal is not repeated.
        teams.Inject(TeamsOperations.SendActivity, TeamsFault.Throttled(TimeSpan.FromSeconds(1)));
        Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() =>
            runs.NotifyUnlinkedAsync(Unlinked(setup, alex, IntegrationUnlinkCause.Person), Ct))).Code);
        var sent = teams.Activities(chat.Id).Count;
        teams.BlockBot(alex, setup.Bot);
        await runs.NotifyUnlinkedAsync(Unlinked(setup, alex, IntegrationUnlinkCause.Person), Ct);
        Assert.Equal(sent, teams.Activities(chat.Id).Count);
    }

    [Fact]
    public async Task A_notice_whose_response_never_arrives_does_not_fail_and_is_not_sent_again_for_its_removal()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var (setup, alex, chat) = await AddressedAsync(fixture, host, teams);
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        // Teams takes the notice and its response is lost: the sender does not know the outcome.
        teams.Inject(TeamsOperations.SendActivity, TeamsFault.DropResponse);
        var removal = Unlinked(setup, alex, IntegrationUnlinkCause.Person);
        await runs.NotifyUnlinkedAsync(removal, Ct);
        await runs.NotifyUnlinkedAsync(removal, Ct);

        // The removal keeps its claim, so its event delivered again makes no further send call.
        Assert.Single(teams.CallsTo(TeamsOperations.SendActivity));
        Assert.Equal([UnlinkNotices.PersonText], teams.Activities(chat.Id).Select(x => x.Text));
        Assert.Equal([(removal.EventId, SendSteps.UnlinkNotice)], await setup.SendClaimsAsync());
    }

    [Fact]
    public async Task A_throttled_notice_leaves_no_claim_and_its_removals_event_delivered_again_sends_it_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var (setup, alex, chat) = await AddressedAsync(fixture, host, teams);
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        teams.Inject(TeamsOperations.SendActivity, TeamsFault.Throttled(TimeSpan.FromSeconds(1)));
        var removal = Unlinked(setup, alex, IntegrationUnlinkCause.Person);
        Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => runs.NotifyUnlinkedAsync(removal, Ct))).Code);
        Assert.Empty(teams.Activities(chat.Id));
        Assert.Empty(await setup.SendClaimsAsync());

        await runs.NotifyUnlinkedAsync(removal, Ct);
        Assert.Equal([UnlinkNotices.PersonText], teams.Activities(chat.Id).Select(x => x.Text));
        Assert.Equal([(removal.EventId, SendSteps.UnlinkNotice)], await setup.SendClaimsAsync());
    }

    [Fact]
    public async Task Each_removal_of_a_persons_link_sends_its_own_notice_and_a_removal_handled_twice_sends_one()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await IntegrationHosts.StartAsync(fixture, teams);
        var (setup, alex, chat) = await AddressedAsync(fixture, host, teams);
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        var (first, second) = (Unlinked(setup, alex, IntegrationUnlinkCause.Person), Unlinked(setup, alex, IntegrationUnlinkCause.Administrator));
        foreach (var removal in new[] { first, first, second, second }) await runs.NotifyUnlinkedAsync(removal, Ct);

        Assert.Equal([UnlinkNotices.PersonText, UnlinkNotices.AdministratorText], teams.Activities(chat.Id).Select(x => x.Text));
        Assert.Equal(2, teams.CallsTo(TeamsOperations.SendActivity).Count);
        Assert.Equal(new[] { first.EventId, second.EventId }.Order(), (await setup.SendClaimsAsync()).Select(x => x.OwnerId).Order());
    }

    // An installation with the address of Alex's 1:1 chat as a link records it; Alex has no link, so a removal's notice is sent.
    private static async Task<(TeamsSetup Setup, TeamsUser Alex, TeamsFakeConversation Chat)> AddressedAsync(IdentityFixture fixture,
        IntegrationHosts host, TeamsFake teams)
    {
        var setup = await TeamsSetup.InstallAsync(fixture, host, teams, profile: null);
        var alex = teams.AddUser(Tenant, "Alex Tester");
        var chat = teams.AddPersonalChat(setup.Bot, alex);
        await using var db = fixture.TenantDb();
        db.TeamsUserAddresses.Add(new()
        {
            TenantId = fixture.Tenant, InstallationId = setup.Installation.InstallationId, ExternalUserId = alex.AadObjectId, UserId = alex.Id,
            ServiceUrl = teams.ServiceUrl(Tenant).AbsoluteUri, RecordedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(Ct);
        return (setup, alex, chat);
    }

    private static IntegrationAccountUnlinked Unlinked(TeamsSetup setup, TeamsUser user, IntegrationUnlinkCause cause) => new()
    {
        EventId = Guid.NewGuid(), TenantId = setup.Installation.TenantId, InstallationId = setup.Installation.InstallationId, ExternalUserId = user.AadObjectId, Cause = cause
    };
}
