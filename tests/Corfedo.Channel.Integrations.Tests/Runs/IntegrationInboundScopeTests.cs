using Corfedo.Channel.Integrations.Slack.Inbound;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Slack;
using Microsoft.EntityFrameworkCore;
using Corfedo.Data.Entities.Integrations;
using IntegrationReplyReason = Corfedo.Data.Entities.Integrations.IntegrationReplyReason;
using static Corfedo.Channel.Integrations.Tests.Runs.IntegrationInboundTests;

namespace Corfedo.Channel.Integrations.Tests.Runs;

/// <summary>
/// Requests to an installation that was not granted every bot scope the app needs: each request checks the scopes its handling uses before
/// calling Slack.
/// </summary>
[Trait("Category", "Integration")]
public sealed class IntegrationInboundScopeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string[] Without(string scope) => [.. SlackManifest.BotScopes.Where(x => x != scope)];

    [Fact]
    public async Task Without_users_read_an_unlinked_user_is_told_the_app_needs_new_permissions_instead_of_a_link_prompt()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture), scopes: Without("users:read"));
        slack.AddUser(new("U0ADA", "ada", "Ada Lovelace", "Ada"));
        var message = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));

        await host.ProcessAsync(message);
        await host.ProcessAsync(message);

        Assert.Empty(slack.CallsTo("users.info"));
        Assert.Empty(slack.Messages);
        var reply = Assert.Single(slack.Ephemerals);
        Assert.Equal(("D0ADA", "U0ADA", SlackInbound.PermissionsMissingText), (reply.Channel, reply.User, reply.Text));
        await using var db = fixture.SystemDb();
        Assert.False(await db.IntegrationLinkRequests.IgnoreQueryFilters().AnyAsync(Ct));
        Assert.Equal(IntegrationReplyReason.PermissionsMissing, (await db.IntegrationInboundReplies.IgnoreQueryFilters().SingleAsync(Ct)).Reason);
    }

    [Fact]
    public async Task Without_files_write_a_linked_users_request_is_told_the_app_needs_new_permissions_and_starts_no_run()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture), scopes: Without("files:write"));
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");

        await host.ProcessAsync(
            Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0")));

        Assert.Equal(SlackInbound.PermissionsMissingText, Assert.Single(slack.Ephemerals).Text);
        await using var db = fixture.SystemDb();
        Assert.False(await db.AgentRuns.IgnoreQueryFilters().AnyAsync(Ct));
        Assert.False(await db.IntegrationSessions.IgnoreQueryFilters().AnyAsync(Ct));
        Assert.Equal(IntegrationReplyReason.PermissionsMissing, (await db.IntegrationInboundReplies.IgnoreQueryFilters().SingleAsync(Ct)).Reason);
    }

    [Fact]
    public async Task Without_chat_write_requests_post_nothing_and_without_assistant_write_no_suggested_prompts_are_set()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture), scopes: ["im:history", "app_mentions:read", "users:read"]);
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");

        var linked = await RecordedAsync(fixture, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));
        var unlinked = await RecordedAsync(fixture, installation, SlackPayloads.MessageIm("D0ADB", "U0ADB", "hi", "2.0"));
        await host.ProcessAsync(linked);
        await host.ProcessAsync(unlinked);
        await host.ProcessAsync(await RecordedAsync(fixture, installation, SlackPayloads.AppHomeOpened("U0ADA", "D0ADA", "messages")));

        Assert.Empty(slack.Calls);
        await using var db = fixture.SystemDb();
        Assert.False(await db.IntegrationInboundReplies.IgnoreQueryFilters().AnyAsync(Ct));
        Assert.False(await db.AgentRuns.IgnoreQueryFilters().AnyAsync(Ct));
        // The questions record that nothing could be posted; opening the Messages tab asks nothing.
        Assert.Equal(new Dictionary<Guid, IntegrationUnansweredReason>
            {
                [linked.InboundId] = IntegrationUnansweredReason.CannotPost, [unlinked.InboundId] = IntegrationUnansweredReason.CannotPost
            }, await UnansweredAsync(fixture));
    }
}
