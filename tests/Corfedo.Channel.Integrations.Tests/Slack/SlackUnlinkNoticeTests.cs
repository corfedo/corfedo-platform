using Corfedo.Channel.Integrations.Links;
using Corfedo.Channel.Integrations.Runs;
using Corfedo.Channel.Integrations.Sends;
using Corfedo.Contracts.Integrations;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Slack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Channel.Integrations.Tests.Runs.IntegrationInboundTests;
using static Corfedo.Channel.Integrations.Tests.Slack.SlackSendStepTests;

namespace Corfedo.Channel.Integrations.Tests.Slack;

/// <summary>
/// A removed Slack link is noticed in the app's direct message with its person, with the text of why it was removed, at most once per
/// removal.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SlackUnlinkNoticeTests
{
    private const string Post = "chat.postMessage";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_removed_link_is_noticed_in_the_direct_message_unless_the_person_linked_again_or_the_integration_no_longer_answers()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        slack.AddUser(new("U0ADA", "ada", "Ada Lovelace"));
        var link = await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        // An administrator's removal reaches the integrations role as an event.
        await host.Invoker.InvokeAsync(new RemoveInstallationAccountLinkRequest { InstallationId = installation.InstallationId, LinkId = link.LinkId },
            new TrustedInvocation(AccessTransport.TestSender(), fixture.Authority), Ct);
        await Corfedo.Testing.Processes.Eventual.UntilAsync(() => Task.FromResult(slack.Messages.Count == 1), "the notice of the removed link");
        Assert.Equal(("D0ADA", UnlinkNotices.AdministratorText), (slack.Messages[0].Channel, slack.Messages[0].Text));

        // Each cause has its text; a person linked again gets none.
        await runs.NotifyUnlinkedAsync(Unlinked(installation.InstallationId, fixture.Tenant, IntegrationUnlinkCause.MembershipEnded), Ct);
        await runs.NotifyUnlinkedAsync(Unlinked(installation.InstallationId, fixture.Tenant, IntegrationUnlinkCause.Person), Ct);
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        await runs.NotifyUnlinkedAsync(Unlinked(installation.InstallationId, fixture.Tenant, IntegrationUnlinkCause.Person), Ct);
        Assert.Equal([UnlinkNotices.AdministratorText, UnlinkNotices.MembershipText, UnlinkNotices.PersonText], slack.Messages.Select(x => x.Text));

        // A refusal is not repeated, and a rate limit is thrown as transient for the subscription's backoff.
        await using (var db = fixture.TenantDb()) await db.IntegrationAccountLinks.ExecuteDeleteAsync(Ct);
        slack.Inject("chat.postMessage", SlackFault.Error("user_not_found"));
        await runs.NotifyUnlinkedAsync(Unlinked(installation.InstallationId, fixture.Tenant, IntegrationUnlinkCause.Person), Ct);
        slack.Inject("chat.postMessage", SlackFault.RateLimited(TimeSpan.FromSeconds(1)));
        var limited = await Assert.ThrowsAnyAsync<Exception>(() => runs.NotifyUnlinkedAsync(Unlinked(installation.InstallationId, fixture.Tenant,
            IntegrationUnlinkCause.Person), Ct));
        Assert.True(Corfedo.Runtime.Scheduling.TransientFailures.Is(limited));

        // A suspended integration sends nothing.
        await SetInstallationStateAsync(fixture, host, installation, Data.Entities.Integrations.IntegrationInstallationState.Suspended);
        await EligibleAsync(host, installation, false);
        var calls = slack.CallsTo("chat.postMessage").Count;
        await runs.NotifyUnlinkedAsync(Unlinked(installation.InstallationId, fixture.Tenant, IntegrationUnlinkCause.Person), Ct);
        Assert.Equal(calls, slack.CallsTo("chat.postMessage").Count);
        Assert.Equal(3, slack.Messages.Count);
    }

    [Fact]
    public async Task A_notice_whose_response_never_arrives_does_not_fail_and_is_not_sent_again_for_its_removal()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        // Slack takes the notice and its response is lost: the sender does not know the outcome.
        slack.Inject(Post, SlackFault.DropResponse);
        var removal = Unlinked(installation.InstallationId, fixture.Tenant, IntegrationUnlinkCause.Person);
        await runs.NotifyUnlinkedAsync(removal, Ct);
        await runs.NotifyUnlinkedAsync(removal, Ct);

        // The removal keeps its claim, so its event delivered again makes no further post call.
        Assert.Single(slack.CallsTo(Post));
        Assert.Equal([("D0ADA", UnlinkNotices.PersonText)], slack.Messages.Select(x => (x.Channel, x.Text)));
        Assert.Equal([(removal.EventId, SendSteps.UnlinkNotice)], await SendClaimsAsync(fixture));
    }

    [Fact]
    public async Task A_rate_limited_notice_leaves_no_claim_and_its_removals_event_delivered_again_sends_it_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        // The rate limit is thrown as transient for the subscription's backoff.
        slack.Inject(Post, SlackFault.RateLimited(TimeSpan.FromSeconds(1)));
        var removal = Unlinked(installation.InstallationId, fixture.Tenant, IntegrationUnlinkCause.Person);
        Assert.True(TransientFailures.Is(await Assert.ThrowsAsync<SlackCallFailure>(() => runs.NotifyUnlinkedAsync(removal, Ct))));
        Assert.Empty(slack.Messages);
        Assert.Empty(await SendClaimsAsync(fixture));

        await runs.NotifyUnlinkedAsync(removal, Ct);
        Assert.Equal([UnlinkNotices.PersonText], slack.Messages.Select(x => x.Text));
        Assert.Equal(2, slack.CallsTo(Post).Count);
        Assert.Equal([(removal.EventId, SendSteps.UnlinkNotice)], await SendClaimsAsync(fixture));
    }

    [Fact]
    public async Task Each_removal_of_a_persons_link_sends_its_own_notice_and_a_removal_handled_twice_sends_one()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        var first = Unlinked(installation.InstallationId, fixture.Tenant, IntegrationUnlinkCause.Person);
        var second = Unlinked(installation.InstallationId, fixture.Tenant, IntegrationUnlinkCause.Administrator);
        foreach (var removal in new[] { first, first, second, second }) await runs.NotifyUnlinkedAsync(removal, Ct);

        Assert.Equal([UnlinkNotices.PersonText, UnlinkNotices.AdministratorText], slack.Messages.Select(x => x.Text));
        Assert.Equal(2, slack.CallsTo(Post).Count);
        Assert.Equal(new[] { first.EventId, second.EventId }.Order(), (await SendClaimsAsync(fixture)).Select(x => x.OwnerId).Order());
    }

    // A removal of Ada's link, each with its own event.
    private static IntegrationAccountUnlinked Unlinked(Guid installationId, Guid tenantId, IntegrationUnlinkCause cause) =>
        new() { EventId = Guid.NewGuid(), TenantId = tenantId, InstallationId = installationId, ExternalUserId = "U0ADA", Cause = cause };
}
