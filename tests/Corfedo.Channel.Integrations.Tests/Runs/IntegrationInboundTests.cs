using Corfedo.Runtime.Execution;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Corfedo.Channel.Integrations.Inbound.Inbox;
using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Channel.Integrations.Links;
using Corfedo.Channel.Integrations.Slack;
using Corfedo.Channel.Integrations.Slack.Inbound;
using Corfedo.Ai.Prompts;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Channel.Integrations.Runs;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Security;
using Corfedo.Runtime.Snapshots;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Slack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Corfedo.Work;
using IntegrationInboundKind = Corfedo.Contracts.Integrations.IntegrationInboundKind;
using IntegrationReplyReason = Corfedo.Data.Entities.Integrations.IntegrationReplyReason;

namespace Corfedo.Channel.Integrations.Tests.Runs;

/// <summary>The integrations role's processing of recorded Slack requests, with Gateway and AI API in process and Slack as its fake.</summary>
[Trait("Category", "Integration")]
public sealed class IntegrationInboundTests
{
    internal const string Token = "xoxb-acme";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_unlinked_user_gets_one_link_prompt_in_the_direct_message_and_starts_no_run()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        slack.AddUser(new("U0ADA", "ada", "Ada Lovelace", "Ada"));
        var message = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));

        await host.ProcessAsync(message);
        await host.ProcessAsync(message);

        var prompt = Assert.Single(slack.Messages);
        var link = $"https://tenant-a.corfedo.test/link/{message.InboundId:D}";
        Assert.Equal(("D0ADA", (string?)null, $"{SlackLinkPrompts.PromptText} <{link}|Link account>"), (prompt.Channel, prompt.ThreadTs, prompt.Text));
        Assert.Equal((link, SlackButton.Action), ((string?)prompt.Blocks![1]!["elements"]![0]!["url"], (string?)prompt.Blocks[1]!["elements"]![0]!["action_id"]));
        Assert.Empty(slack.Ephemerals);
        await using var db = fixture.SystemDb();
        var request = await db.IntegrationLinkRequests.IgnoreQueryFilters().SingleAsync(Ct);
        Assert.Equal((message.InboundId, installation.InstallationId, "U0ADA", "Ada", "D0ADA", prompt.Ts),
            (request.RequestId, request.InstallationId, request.ExternalUserId, request.ExternalDisplayName, request.PromptChannelId, request.PromptMessageId));
        // The prompt's update is due at the request's expiry: its subscription's one outstanding job, which has no subject to read it by.
        var due = await db.Database.SqlQuery<DateTimeOffset>($"""
            SELECT due_at AS "Value" FROM work.jobs WHERE definition = {LinkPromptUpdates.Definition.Key} AND outcome IS NULL
            """).SingleAsync(Ct);
        Assert.InRange(due - request.CreatedAt, IntegrationLinkRequest.Lifetime - TimeSpan.FromSeconds(5), IntegrationLinkRequest.Lifetime + TimeSpan.FromSeconds(5));
        Assert.False(await db.AgentRuns.IgnoreQueryFilters().AnyAsync(Ct));
        // Delivery health shows the prompt as a reply.
        var reply = await db.IntegrationInboundReplies.IgnoreQueryFilters().SingleAsync(Ct);
        Assert.Equal((message.InboundId, IntegrationReplyReason.LinkPrompt), (reply.InboundId, reply.Reason));
    }

    [Fact]
    public async Task One_app_installed_in_two_workspaces_answers_each_workspaces_requests_with_that_installation_and_its_bot_token()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var profile = await ProfileAsync(fixture);
        var acme = await InstallAsync(fixture, host, slack, profile);
        var beta = await InstallAsync(fixture, host, slack, profile, token: "xoxb-beta", app: acme.AppId);
        await IntegrationTestData.LinkAsync(fixture, acme, fixture.Actor, "U0ADA");
        await IntegrationTestData.LinkAsync(fixture, beta, fixture.Actor, "U0BEA");
        slack.AddUser(new("U0NEW", "new", "New Person", "New"));

        // The same channel and thread IDs in both workspaces are separate sessions.
        var fromAcme = Received(acme, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));
        var fromBeta = Received(beta, SlackPayloads.MessageIm("D0ADA", "U0BEA", "Where is the index built?", "1.0"));
        var unlinked = Received(beta, SlackPayloads.MessageIm("D0NEW", "U0NEW", "Where is the index built?", "2.0"));
        foreach (var message in new[] { fromAcme, fromBeta, unlinked }) await host.ProcessAsync(message);

        await using var db = fixture.SystemDb();
        var deliveries = await db.IntegrationDeliveries.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(x => x.InboundId, Ct);
        Assert.Equal(new[] { fromAcme.InboundId, fromBeta.InboundId }.Order(), deliveries.Keys.Order());
        Assert.Equal((acme.InstallationId, beta.InstallationId), (deliveries[fromAcme.InboundId].InstallationId, deliveries[fromBeta.InboundId].InstallationId));
        var credentials = await db.AgentRuns.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.CredentialReference, Ct);
        Assert.Equal((acme.InstallationId, beta.InstallationId),
            (credentials[deliveries[fromAcme.InboundId].RunId], credentials[deliveries[fromBeta.InboundId].RunId]));
        Assert.NotEqual(deliveries[fromAcme.InboundId].ConversationId, deliveries[fromBeta.InboundId].ConversationId);
        Assert.Equal(new[] { acme.InstallationId, beta.InstallationId }.Order(),
            (await db.IntegrationSessions.IgnoreQueryFilters().AsNoTracking().Where(x => x.ActiveInboundId != null).Select(x => x.InstallationId).ToListAsync(Ct)).Order());
        // The unlinked user of the second workspace is prompted with that installation's bot token.
        Assert.Equal(["xoxb-beta", "xoxb-beta"], slack.Calls.Where(x => x.Method is "users.info" or "chat.postMessage").Select(x => x.Token));
        Assert.Equal(beta.InstallationId, (await db.IntegrationLinkRequests.IgnoreQueryFilters().SingleAsync(Ct)).InstallationId);
    }

    [Fact]
    public async Task A_request_whose_processing_fails_after_it_was_recorded_is_retried_and_answered_once_and_its_body_is_cleared()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        slack.AddUser(new("U0ADA", "ada", "Ada Lovelace", "Ada"));
        // Slack fails the first call that processing makes, after the request was recorded due.
        slack.Inject("users.info", SlackFault.Error("internal_error"));
        var message = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));

        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = new Corfedo.Data.Context.CorfedoDbContext(scope.ServiceProvider.GetRequiredService<DbContextOptions<Corfedo.Data.Context.CorfedoDbContext>>(),
                         new Corfedo.Data.Execution.DatabaseAccessScope { Kind = Corfedo.Data.Execution.DatabaseAccessKind.System }))
            Assert.True(await IntegrationInbox.RecordAsync(db, scope.ServiceProvider.GetRequiredService<IWorkSignals>(),
                new() { AppId = installation.AppId, Provider = IntegrationProviderKind.Slack, Kind = IntegrationInboundKind.Event, DeduplicationKey = "Ev1", TenantId = installation.TenantId, Payload = message.Payload },
                DateTimeOffset.UtcNow, Ct));

        await slack.WaitUntilAsync(() => slack.Messages.Count == 1, TimeSpan.FromSeconds(30));
        await Task.Delay(InboundProcessingSchedule.RetryDelays[0], Ct);
        Assert.Equal(2, slack.CallsTo("users.info").Count);
        var prompt = Assert.Single(slack.Messages);
        Assert.StartsWith(SlackLinkPrompts.PromptText, prompt.Text, StringComparison.Ordinal);
        await using var check = fixture.SystemDb();
        Assert.Equal(installation.InstallationId, (await check.IntegrationLinkRequests.IgnoreQueryFilters().SingleAsync(Ct)).InstallationId);
        // The processing ended with the request's lease: the body is cleared and no failure is recorded.
        await InboundEndedAsync(host, (await check.IntegrationInboundRecords.SingleAsync(Ct)).InboundId);
        var record = await check.IntegrationInboundRecords.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(((string?)null, (IntegrationInboundFailure?)null), (record.Payload, record.Failure));
    }

    [Fact]
    public async Task A_channel_requests_prompt_goes_to_the_direct_message_and_each_prompt_says_whether_its_link_was_used_or_expired()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture), answerIn: ["C0GEN"]);
        slack.AddUser(new("U0ADA", "ada", "Ada Lovelace"));
        slack.AddUser(new("U0ADB", "bob", "Bob Builder"));
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        var direct = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "hi", "1.0"));
        var mention = Received(installation, SlackPayloads.AppMention("C0GEN", "U0ADB", "<@U0BOT> who calls the indexer?", "2.0"));
        await host.ProcessAsync(direct);
        await host.ProcessAsync(mention);

        Assert.Equal([("D0ADA", (string?)null), ("D0ADB", null)], slack.Messages.Select(x => (x.Channel, x.ThreadTs)));
        var pointer = Assert.Single(slack.Ephemerals);
        Assert.Equal(("C0GEN", "U0ADB", (string?)null), (pointer.Channel, pointer.User, pointer.ThreadTs));
        Assert.Equal($"{SlackLinkPrompts.PointerText} <https://slack.com/app_redirect?app=A0TEST&team={installation.ExternalWorkspaceId}|Open direct message>",
            pointer.Text);

        // The channel requester links; the other request expires unused.
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADB");
        await runs.UpdateLinkPromptAsync(new() { TenantId = installation.TenantId, RequestId = direct.InboundId }, Ct);
        await runs.UpdateLinkPromptAsync(new() { TenantId = installation.TenantId, RequestId = mention.InboundId }, Ct);
        await runs.UpdateLinkPromptAsync(new() { TenantId = installation.TenantId, RequestId = Guid.NewGuid() }, Ct);

        Assert.Equal([(SlackLinkPrompts.ExpiredText, 1), (SlackLinkPrompts.LinkedText, 1)], slack.Messages.Select(x => (x.Text, x.Updates)));
        Assert.All(slack.Messages, x => Assert.Single(x.Blocks!.AsArray()));
        await using var db = fixture.SystemDb();
        Assert.False(await db.AgentRuns.IgnoreQueryFilters().AnyAsync(Ct));
    }

    [Fact]
    public async Task A_linked_users_request_starts_one_run_over_integration_in_the_conversation_of_its_thread()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture), answerIn: ["C0GEN"]);
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        var first = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?\nAnd why?", "1.0"));
        // The AI API process's invoker receives the start over its internal listener from the integrations caller.
        var operations = new System.Collections.Concurrent.ConcurrentQueue<System.Diagnostics.Activity>();
        using (var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == "Corfedo.Operations",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = operations.Enqueue
        })
        {
            System.Diagnostics.ActivitySource.AddActivityListener(listener);
            await host.ProcessAsync(first);
            Assert.Contains(operations, operation => operation.OperationName == "ai.runs.start" && (string?)operation.GetTagItem("transport") == "remote"
                && (string?)operation.GetTagItem("channel") == "integration");
        }
        await host.ProcessAsync(first);
        // A reply in the request's thread waits for the thread's delivery to end, then continues its conversation. Its wait does not count
        // towards abandonment: it was received longer ago than processing tries a request.
        var reply = await RecordedAsync(fixture, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "And the shards?", "2.0", threadTs: "1.0"),
            DateTimeOffset.UtcNow - Corfedo.Features.Integrations.Inbox.IntegrationInboundSchedule.Abandoned - TimeSpan.FromMinutes(1));
        await host.ProcessAsync(reply);
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(1, await db.AgentRuns.CountAsync(Ct));
            Assert.Equal([reply.InboundId], await db.IntegrationSessionRequests.Select(x => x.InboundId).ToArrayAsync(Ct));
        }
        // The thread's run ends (these hosts run no executor), then its delivery.
        await using (var system = fixture.TenantDb())
            await host.Invoker.InvokeAsync(new Corfedo.Contracts.Ai.CancelAgentRunRequest
                { RunId = (await system.AgentRuns.SingleAsync(Ct)).Id }, new TrustedInvocation(Workloads.Caller(PlatformRole.Web)!, fixture.Authority), Ct);
        // Leaving the thread makes the waiting reply due again with its body, which the integrations process claims.
        await EndDeliveryAsync(fixture, host, first.InboundId);
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.TenantDb();
            return await db.AgentRuns.CountAsync(Ct) == 2;
        }, "the waiting reply's run", TimeSpan.FromSeconds(30));
        await InboundEndedAsync(host, reply.InboundId);
        await using (var db = fixture.SystemDb())
        {
            var record = await db.IntegrationInboundRecords.AsNoTracking().SingleAsync(x => x.InboundId == reply.InboundId, Ct);
            Assert.Equal(((string?)null, (IntegrationInboundFailure?)null), (record.Payload, record.Failure));
        }
        // A mention of the bot in a served channel starts another conversation.
        await host.ProcessAsync(Received(installation, SlackPayloads.AppMention("C0GEN", "U0ADA", "<@U0BOT> who calls the indexer?", "3.0")));
        // The bot's own messages and edits are not requests.
        var own = SlackPayloads.MessageIm("D0ADA", "U0BOT", "an answer", "4.0");
        var edit = SlackPayloads.MessageIm("D0ADA", "U0ADA", "edited", "5.0");
        edit["subtype"] = "message_changed";
        await host.ProcessAsync(Received(installation, own));
        await host.ProcessAsync(Received(installation, edit));

        await using var check = fixture.TenantDb();
        var started = await check.AgentRuns.OrderBy(x => x.CreatedAt).ToListAsync(Ct);
        Assert.Equal(3, started.Count);
        Assert.All(started, run => Assert.Equal((AgentRunOrigin.Integration, installation.InstallationId, IntegrationProviders.Slack, fixture.Actor),
            (run.Origin, run.CredentialReference, run.ClientName, run.EffectiveActorId)));
        // A Slack run reads code, and the dependencies and security findings its search_code scope qualifiers need.
        Assert.All(started, run => Assert.Equal((long)(RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead | RepositoryPermissions.DependenciesRead
            | RepositoryPermissions.SecurityRead), run.Authority.RepositoryPermissions));
        Assert.Equal(started[0].ConversationId, started[1].ConversationId);
        Assert.NotEqual(started[0].ConversationId, started[2].ConversationId);
        var asked = await check.ConversationMessages.ToDictionaryAsync(x => x.MessageId, Ct);
        Assert.Equal(["Where is the index built?\nAnd why?", "And the shards?", "who calls the indexer?"], started.Select(x => asked[x.MessageId].Text));
        Assert.Equal(first.InboundId, asked[started[0].MessageId].ClientMessageId);
        var bindings = await check.IntegrationConversationBindings.OrderBy(x => x.BoundAt).ToListAsync(Ct);
        Assert.Equal([("D0ADA", "1.0"), ("C0GEN", "3.0")], bindings.Select(x => (x.ExternalChannelId, x.ExternalThreadId)));
        // Each run has its delivery to its thread, for the requester, with a title to set while the thread has none.
        var deliveries = await (from delivery in check.IntegrationDeliveries join slackDelivery in check.SlackDeliveries on delivery.RunId equals slackDelivery.RunId
                                orderby delivery.CreatedAt select new { delivery, slackDelivery }).ToListAsync(Ct);
        Assert.Equal(started.Select(x => x.Id), deliveries.Select(x => x.delivery.RunId));
        Assert.Equal([("D0ADA", "1.0", "Where is the index built?"), ("D0ADA", "1.0", "And the shards?"), ("C0GEN", "3.0", "who calls the indexer?")],
            deliveries.Select(x => (x.delivery.ExternalChannelId, x.delivery.ExternalThreadId, x.slackDelivery.Title)));
        Assert.All(deliveries, x => Assert.Equal((fixture.Actor, "U0ADA", installation.ExternalWorkspaceId, SlackDeliveryState.Pending),
            (x.delivery.ActorId, x.slackDelivery.RecipientUserId, x.slackDelivery.RecipientTeamId, x.slackDelivery.State)));
        Assert.Empty(slack.Ephemerals);
    }

    [Fact]
    public async Task Channel_mentions_outside_the_channel_mode_get_one_reply_and_start_no_run_and_slack_connect_channels_are_answered_like_others()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture), answerIn: ["C0GEN"], mode: Corfedo.Data.Entities.Integrations.IntegrationChannelMode.Off);
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");

        var mention = Received(installation, SlackPayloads.AppMention("C0GEN", "U0ADA", "<@U0BOT> who calls the indexer?", "1.0"));
        await host.ProcessAsync(mention);
        await host.ProcessAsync(mention);

        Assert.Equal([("C0GEN", "U0ADA")], slack.Ephemerals.Select(x => (x.Channel, x.User)));
        Assert.Equal(SlackInbound.DirectMessagesOnlyText + " <https://slack.com/app_redirect?app=A0TEST&team=" + installation.ExternalWorkspaceId
            + "|Open direct message>", slack.Ephemerals[0].Text);
        // Selected channels answer only those; every channel the app is in answers the others too.
        await ChangeInstallationAsync(fixture, host, installation, x => x.ChannelMode = Corfedo.Data.Entities.Integrations.IntegrationChannelMode.Selected);
        var unselected = Received(installation, SlackPayloads.AppMention("C0ENG", "U0ADA", "<@U0BOT> who calls the indexer?", "3.0"));
        await host.ProcessAsync(unselected);
        Assert.Equal(("C0ENG", "U0ADA"), (slack.Ephemerals[1].Channel, slack.Ephemerals[1].User));
        Assert.StartsWith(SlackInbound.OtherChannelText + " <https://slack.com/app_redirect", slack.Ephemerals[1].Text);
        await using (var db = fixture.SystemDb())
            Assert.False(await db.AgentRuns.IgnoreQueryFilters().AnyAsync(Ct));
        await ChangeInstallationAsync(fixture, host, installation, x => x.ChannelMode = Corfedo.Data.Entities.Integrations.IntegrationChannelMode.All);
        // A Slack Connect channel, shared with other organizations, is answered like any other channel the installation answers in.
        var shared = SlackPayloads.EventCallback("A0TEST", installation.ExternalWorkspaceId, "Ev0SHARED",
            SlackPayloads.AppMention("C0ENG", "U0ADA", "<@U0BOT> who calls the indexer?", "4.0"), "U0BOT");
        shared["is_ext_shared_channel"] = true;
        await host.ProcessAsync(Received(installation, SlackPayloads.AppMention("C0ENG", "U0ADA", "<@U0BOT> who calls the indexer?", "4.0"))
            with { Payload = shared.ToJsonString() });
        await using var check = fixture.SystemDb();
        Assert.Equal(1, await check.AgentRuns.IgnoreQueryFilters().CountAsync(Ct));
        Assert.Equal(2, slack.Ephemerals.Count);
        Assert.Equal(new Dictionary<Guid, IntegrationReplyReason>
            {
                [mention.InboundId] = IntegrationReplyReason.DirectMessagesOnly, [unselected.InboundId] = IntegrationReplyReason.ChannelNotSelected
            },
            await check.IntegrationInboundReplies.IgnoreQueryFilters().ToDictionaryAsync(x => x.InboundId, x => x.Reason, Ct));
    }

    [Fact]
    public async Task A_missing_profile_and_a_spending_limit_are_replied_once_and_leave_the_thread_free()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var profile = await ProfileAsync(fixture);
        var installation = await InstallAsync(fixture, host, slack, profile);
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        await ChangeInstallationAsync(fixture, host, installation, x => x.ProfileId = null);
        var unconfigured = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));
        await host.ProcessAsync(unconfigured);
        await host.ProcessAsync(unconfigured);

        var month = new DateOnly(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1);
        await ChangeInstallationAsync(fixture, host, installation, x => x.ProfileId = profile);
        await using (var db = fixture.TenantDb())
        {
            db.AiTenantSettings.Add(new() { TenantId = fixture.Tenant, Revision = 1, ActorMonthlyLimit = 2m });
            var connection = await db.AgentProfileVersions.Where(x => x.ProfileId == profile).Select(x => x.ProviderConnectionId).SingleAsync(Ct);
            db.Add(new AiModelPrice { TenantId = fixture.Tenant, ProviderConnectionId = connection, Model = "claude-haiku-5-5", InputPerMillion = 1m, OutputPerMillion = 1m });
            db.AiActorMonthlySpend.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.Actor, Month = month, Amount = 2.5m });
            await db.SaveChangesAsync(Ct);
        }
        var limited = Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "2.0"));
        await host.ProcessAsync(limited);
        await host.ProcessAsync(limited);

        Assert.Equal(2, slack.Ephemerals.Count);
        Assert.Contains("Ask a Corfedo administrator to choose one", slack.Ephemerals[0].Text);
        Assert.Contains("You have reached your monthly AI spending limit. It resets on "
            + month.AddMonths(1).ToString("MMMM d", System.Globalization.CultureInfo.InvariantCulture) + ".", slack.Ephemerals[1].Text);
        await using var check = fixture.TenantDb();
        Assert.False(await check.AgentRuns.AnyAsync(Ct));
        Assert.False(await check.IntegrationSessions.AnyAsync(Ct));
        Assert.Equal(new Dictionary<Guid, IntegrationReplyReason>
            {
                [unconfigured.InboundId] = IntegrationReplyReason.NoProfile, [limited.InboundId] = IntegrationReplyReason.SpendingLimit
            },
            await check.IntegrationInboundReplies.ToDictionaryAsync(x => x.InboundId, x => x.Reason, Ct));
    }

    // The installation's profile grants nothing: a linked member outside its groups is answered as on Web.
    [Fact]
    public async Task A_linked_user_who_may_not_use_the_profile_is_replied_once_and_leaves_the_thread_free()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var profile = await ProfileAsync(fixture);
        await using (var db = fixture.TenantDb())
        {
            (await db.AgentProfiles.SingleAsync(x => x.ProfileId == profile, Ct)).Availability = AgentProfileAvailability.Groups;
            await db.SaveChangesAsync(Ct);
        }
        var installation = await InstallAsync(fixture, host, slack, profile);
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.OtherActor, "U0BOB");
        var request = Received(installation, SlackPayloads.MessageIm("D0BOB", "U0BOB", "Where is the index built?", "1.0"));
        await host.ProcessAsync(request);
        await host.ProcessAsync(request);

        var reply = Assert.Single(slack.Ephemerals);
        Assert.Equal(("D0BOB", "U0BOB", "I can't answer with this Slack app's AI profile: it was removed, or you don't have access to it. Ask a Corfedo administrator."),
            (reply.Channel, reply.User, reply.Text));
        await using var check = fixture.TenantDb();
        Assert.Equal(IntegrationReplyReason.ProfileUnavailable, (await check.IntegrationInboundReplies.SingleAsync(Ct)).Reason);
        Assert.False(await check.AgentRuns.AnyAsync(Ct));
        Assert.False(await check.IntegrationSessions.AnyAsync(Ct));
    }

    [Fact]
    public async Task A_stop_by_the_requester_cancels_the_threads_run_and_prompts_follow_their_event()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        await host.ProcessAsync(Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0")));

        await host.ProcessAsync(Received(installation, SlackPayloads.AgentSessionStopped("D0ADA", "1.0", "U0BEA")));
        await using (var db = fixture.TenantDb())
            Assert.Null((await db.AgentRuns.SingleAsync(Ct)).Outcome);
        await host.ProcessAsync(Received(installation, SlackPayloads.AgentSessionStopped("D0ADA", "1.0", "U0ADA")));
        await host.ProcessAsync(Received(installation, SlackPayloads.AppHomeOpened("U0ADA", "D0ADA", "messages")));
        await host.ProcessAsync(Received(installation, SlackPayloads.AppHomeOpened("U0ADA", "D0ADA", "home")));

        await using var check = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Cancelled, (await check.AgentRuns.SingleAsync(Ct)).Outcome);
        var prompts = Assert.Single(slack.SuggestedPrompts);
        Assert.Equal(("D0ADA", null, 3), (prompts.ChannelId, prompts.ThreadTs, prompts.Prompts.Count));
    }

    [Fact]
    public async Task Requests_of_an_unknown_or_inactive_installation_start_no_work()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");

        await host.ProcessAsync(Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "hi", "1.0")) with
            { Payload = SlackPayloads.EventCallback("A0TEST", "T0OTHER", "Ev0", SlackPayloads.MessageIm("D0ADA", "U0ADA", "hi", "1.0")).ToJsonString() });
        await host.ProcessAsync(Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "hi", "1.0")) with { TenantId = fixture.OtherTenant });
        var detail = await host.Invoker.InvokeAsync(new GetIntegrationInstallationRequest
            { InstallationId = installation.InstallationId }, Admin(fixture), Ct);
        await host.Invoker.InvokeAsync(new SuspendIntegrationInstallationRequest
            { InstallationId = installation.InstallationId, ExpectedRevision = detail.Installation.Summary.Revision }, Admin(fixture), Ct);
        await EligibleAsync(host, installation, false);
        await host.ProcessAsync(Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "hi", "2.0")));

        await using var db = fixture.SystemDb();
        Assert.False(await db.AgentRuns.IgnoreQueryFilters().AnyAsync(Ct));
        Assert.Empty(slack.Calls);
    }

    // A question that processing leaves without an answer or a reply records why; other events record nothing.
    [Fact]
    public async Task An_empty_mention_and_questions_to_a_suspended_reinstall_needing_or_disabled_installation_record_why_they_were_not_answered()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture), answerIn: ["C0GEN"]);
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");

        var empty = await RecordedAsync(fixture, installation, SlackPayloads.AppMention("C0GEN", "U0ADA", " <@U0BOT> ", "1.0"));
        await host.ProcessAsync(empty);
        await SetInstallationStateAsync(fixture, host, installation, IntegrationInstallationState.Suspended);
        var suspended = await RecordedAsync(fixture, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "2.0"));
        await host.ProcessAsync(suspended);
        await host.ProcessAsync(await RecordedAsync(fixture, installation, SlackPayloads.AppHomeOpened("U0ADA", "D0ADA", "messages")));
        await SetInstallationStateAsync(fixture, host, installation, IntegrationInstallationState.ReauthorizationRequired);
        var reinstall = await RecordedAsync(fixture, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "3.0"));
        await host.ProcessAsync(reinstall);
        await SetInstallationStateAsync(fixture, host, installation, IntegrationInstallationState.Active);
        await SetAppStateAsync(fixture, host, installation, IntegrationAppState.Disabled);
        var disabled = await RecordedAsync(fixture, installation, SlackPayloads.AppMention("C0GEN", "U0ADA", "<@U0BOT> where?", "4.0"));
        await host.ProcessAsync(disabled);

        Assert.Empty(slack.Calls);
        Assert.Equal(new Dictionary<Guid, IntegrationUnansweredReason>
            {
                [empty.InboundId] = IntegrationUnansweredReason.EmptyQuestion,
                [suspended.InboundId] = IntegrationUnansweredReason.InstallationSuspended,
                [reinstall.InboundId] = IntegrationUnansweredReason.ReauthorizationRequired,
                [disabled.InboundId] = IntegrationUnansweredReason.AppDisabled
            }, await UnansweredAsync(fixture));
        await using var db = fixture.SystemDb();
        Assert.False(await db.AgentRuns.IgnoreQueryFilters().AnyAsync(Ct));
    }

    // A start refused because the installation stopped being eligible after the request was admitted releases the thread and records why.
    [Fact]
    public async Task A_start_refused_as_unauthenticated_releases_the_thread_and_records_that_the_installation_is_no_longer_active()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack, gateway: inner => new UnauthenticatedStarts(inner));
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");

        var question = await RecordedAsync(fixture, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        await host.ProcessAsync(question);

        Assert.Empty(slack.Calls);
        Assert.Equal(new Dictionary<Guid, IntegrationUnansweredReason>
            { [question.InboundId] = IntegrationUnansweredReason.InstallationInactive }, await UnansweredAsync(fixture));
        await using var db = fixture.TenantDb();
        Assert.False(await db.IntegrationSessions.AnyAsync(Ct));
    }

    // The AI API refuses the start as unauthenticated; the integrations process's other calls reach it.
    private sealed class UnauthenticatedStarts(IGateway inner) : IGateway
    {
        public ValueTask<T> InvokeAsync<T>(IOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default) =>
            operation is StartAgentRunRequest
                ? throw new OperationFailure(FailureCode.Unauthenticated, "The integration installation is not eligible.")
                : inner.InvokeAsync(operation, authority, cancellationToken);

        public IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default) =>
            inner.StreamAsync(operation, authority, cancellationToken);
    }

    // Every AI call through a suspended installation, including the read of a conversation whose run has ended, fails before the Gateway.
    [Fact]
    public async Task An_ineligible_installation_mints_no_authority_and_reaches_no_destination()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        var gateway = new CountingGateway();
        using var host = await StartAsync(fixture, slack, gateway: gateway.Wrap);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        var runs = host.Services.GetRequiredService<IntegrationRuns>();
        await host.ProcessAsync(Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0")));
        Guid run, conversation;
        await using (var db = fixture.TenantDb())
            (run, conversation) = await db.AgentRuns.Select(x => new ValueTuple<Guid, Guid>(x.Id, x.ConversationId)).SingleAsync(Ct);
        await host.Invoker.InvokeAsync(new CancelAgentRunRequest { RunId = run },
            new TrustedInvocation(Workloads.Caller(PlatformRole.Web)!, fixture.Authority), Ct);
        var actor = new Corfedo.Channel.Integrations.Sessions.IntegrationActor
        {
            TenantId = fixture.Tenant, InstallationId = installation.InstallationId, ActorId = fixture.Actor, ClientName = IntegrationProviders.Slack
        };
        Assert.Single((await runs.GetConversationAsync(actor, new() { ConversationId = conversation, Limit = 1 }, Ct)).Messages);
        var calls = gateway.Calls;

        await SetInstallationStateAsync(fixture, host, installation, IntegrationInstallationState.Suspended);
        foreach (var call in new Func<Task>[]
                 {
                     () => runs.GetConversationAsync(actor, new() { ConversationId = conversation, Limit = 1 }, Ct),
                     () => runs.StartAsync(actor, new() { ClientMessageId = Guid.NewGuid(), Text = "Again?", ProfileId = installation.ProfileId!.Value }, Ct),
                     () => runs.CancelAsync(actor, run, Ct),
                     async () => { await foreach (var _ in runs.WatchAsync(actor, run, null, Ct)) { } }
                 })
            Assert.Equal(FailureCode.Unauthenticated, (await Assert.ThrowsAsync<OperationFailure>(call)).Code);
        Assert.Equal(calls, gateway.Calls);
    }

    private sealed class CountingGateway
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public IGateway Wrap(IGateway inner) => new Counted(inner, this);

        private sealed class Counted(IGateway inner, CountingGateway owner) : IGateway
        {
            public ValueTask<T> InvokeAsync<T>(IOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref owner._calls);
                return inner.InvokeAsync(operation, authority, cancellationToken);
            }

            public IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref owner._calls);
                return inner.StreamAsync(operation, authority, cancellationToken);
            }
        }
    }

    // Requests already accepted keep being processed while the app is a draft (Ready back to Draft); a disabled app's make no Slack calls.
    [Fact]
    public async Task A_draft_apps_requests_are_processed_and_a_disabled_apps_start_no_work_and_make_no_slack_calls()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADB");
        await SetAppStateAsync(fixture, host, installation, IntegrationAppState.Draft);
        slack.AddUser(new("U0ADA", "ada", "Ada Lovelace"));

        await host.ProcessAsync(Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "hi", "1.0")));
        Assert.Single(slack.Messages);
        var calls = slack.Calls.Count;

        await SetAppStateAsync(fixture, host, installation, IntegrationAppState.Disabled);
        await host.ProcessAsync(Received(installation, SlackPayloads.MessageIm("D0ADB", "U0ADB", "Where is the index built?", "2.0")));
        await host.ProcessAsync(Received(installation, SlackPayloads.MessageIm("D0ADC", "U0ADC", "hi", "3.0")));
        await host.ProcessAsync(Received(installation, SlackPayloads.AppHomeOpened("U0ADB", "D0ADB", "messages")));

        Assert.Equal(calls, slack.Calls.Count);
        await using var db = fixture.SystemDb();
        Assert.False(await db.AgentRuns.IgnoreQueryFilters().AnyAsync(Ct));
    }

    // Changes the app's state with its announcement, and waits until the integrations role's credential sees it.
    internal static async Task SetAppStateAsync(IdentityFixture fixture, IHost host, IntegrationInstallation installation, IntegrationAppState state)
    {
        await using (var db = fixture.TenantDb())
        {
            var app = await db.IntegrationApps.SingleAsync(x => x.AppId == installation.AppId, Ct);
            app.State = state;
            app.Revision++;
            Corfedo.Runtime.Changes.ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.IntegrationApp, app.TenantId, app.AppId, app.Revision);
            await db.SaveChangesAsync(Ct);
        }
        await EligibleAsync(host, installation, state != IntegrationAppState.Disabled);
    }

    // Changes the installation's state with its announcement, and waits until the integrations role's credential sees it.
    internal static Task SetInstallationStateAsync(IdentityFixture fixture, IHost host, IntegrationInstallation installation,
        IntegrationInstallationState state) => ChangeInstallationAsync(fixture, host, installation, x => x.State = state);

    // Changes the installation with its announcement, and waits until the integrations role's credential has its revision.
    internal static async Task ChangeInstallationAsync(IdentityFixture fixture, IHost host, IntegrationInstallation installation, Action<IntegrationInstallation> change)
    {
        long revision;
        await using (var db = fixture.TenantDb())
        {
            var stored = await db.IntegrationInstallations.SingleAsync(x => x.InstallationId == installation.InstallationId, Ct);
            change(stored);
            revision = ++stored.Revision;
            Corfedo.Runtime.Changes.ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.IntegrationInstallation, stored.TenantId,
                stored.InstallationId, revision);
            await db.SaveChangesAsync(Ct);
        }
        var credentials = host.Services.GetRequiredService<SnapshotStore<Guid, IntegrationCredential>>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while ((await credentials.GetAsync(installation.InstallationId, timeout.Token))?.Revision != revision) await Task.Delay(20, timeout.Token);
    }

    // Waits until the integrations role's credential of the installation has the eligibility.
    internal static async Task EligibleAsync(IHost host, IntegrationInstallation installation, bool eligible)
    {
        var credentials = host.Services.GetRequiredService<SnapshotStore<Guid, IntegrationCredential>>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while ((await credentials.GetAsync(installation.InstallationId, timeout.Token))?.Eligible != eligible) await Task.Delay(20, timeout.Token);
    }

    [Fact]
    public async Task App_uninstalled_uninstalls_the_installation_once_and_later_lifecycle_events_change_nothing()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        await IntegrationTestData.LinkRequestAsync(fixture, installation, "U0BEA");
        await host.ProcessAsync(Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0")));

        await host.ProcessAsync(Received(installation, SlackPayloads.AppUninstalled()));

        await using (var db = fixture.TenantDb())
        {
            var stored = await db.IntegrationInstallations.SingleAsync(Ct);
            Assert.Equal((IntegrationInstallationState.Uninstalled, (Guid?)null, 2L), (stored.State, stored.CredentialSecretId, stored.Revision));
            Assert.NotNull(stored.UninstalledAt);
            Assert.False(await db.IntegrationAccountLinks.AnyAsync(Ct));
            Assert.False(await db.IntegrationLinkRequests.AnyAsync(Ct));
            Assert.False(await db.IntegrationConversationBindings.AnyAsync(Ct));
            Assert.False(await db.SecretEnvelopes.AnyAsync(x => x.Purpose == SlackInstallHandlers.BotTokenPurpose, Ct));
            var audit = await db.AuditEvents.SingleAsync(x => x.Action == AuditActions.IntegrationUninstalled.Name, Ct);
            Assert.Equal((AuditSourceKind.Worker, SlackLifecycle.Source), (audit.Source, audit.SourceName));
        }
        Assert.Equal(1, await PublishedAsync(fixture));

        // Uninstalled is final: a repeated uninstall and a later revocation change nothing.
        await host.ProcessAsync(Received(installation, SlackPayloads.AppUninstalled()));
        await host.ProcessAsync(Received(installation, SlackPayloads.TokensRevoked(["U0BOT"], ["U0ADA"])));
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal((IntegrationInstallationState.Uninstalled, 2L), await StateAsync(db));
            Assert.Equal(1, await db.AuditEvents.CountAsync(x => x.SubjectKey == installation.InstallationId.ToString("D"), Ct));
        }
        Assert.Equal(1, await PublishedAsync(fixture));
    }

    [Fact]
    public async Task Tokens_revoked_removes_the_links_of_users_and_requires_reauthorization_once_for_the_bot()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
        await IntegrationTestData.LinkAsync(fixture, installation, fixture.OtherActor, "U0BEA");

        await host.ProcessAsync(Received(installation, SlackPayloads.TokensRevoked([], ["U0ADA"])));
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(["U0BEA"], await db.IntegrationAccountLinks.Select(x => x.ExternalUserId).ToArrayAsync(Ct));
            Assert.Equal((IntegrationInstallationState.Active, 1L), await StateAsync(db));
            var unlinked = await db.AuditEvents.SingleAsync(x => x.Action == AuditActions.IntegrationAccountUnlinked.Name, Ct);
            Assert.Contains("token_revoked", unlinked.Detail);
        }
        Assert.Equal(0, await PublishedAsync(fixture));

        await host.ProcessAsync(Received(installation, SlackPayloads.TokensRevoked(["U0BOT"], [])));
        await host.ProcessAsync(Received(installation, SlackPayloads.TokensRevoked(["U0BOT"], [])));
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal((IntegrationInstallationState.ReauthorizationRequired, 2L),
                await StateAsync(db));
            Assert.Equal(1, await db.AuditEvents.CountAsync(x => x.Action == AuditActions.IntegrationReauthorizationRequired.Name, Ct));
            Assert.Equal(["U0BEA"], await db.IntegrationAccountLinks.Select(x => x.ExternalUserId).ToArrayAsync(Ct));
        }
        Assert.Equal(1, await PublishedAsync(fixture));
    }

    [Fact]
    public async Task A_bot_token_rejected_on_a_link_prompt_requires_reauthorization_and_stores_no_link_request()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        slack.RevokeToken(Token);

        await host.ProcessAsync(
            Received(installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0")));

        Assert.Single(slack.CallsTo("users.info"));
        Assert.Empty(slack.CallsTo("chat.postEphemeral"));
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(IntegrationInstallationState.ReauthorizationRequired, (await db.IntegrationInstallations.SingleAsync(Ct)).State);
            Assert.False(await db.IntegrationLinkRequests.AnyAsync(Ct));
            Assert.Equal(1, await db.AuditEvents.CountAsync(x => x.Action == AuditActions.IntegrationReauthorizationRequired.Name, Ct));
        }
        Assert.Equal(1, await PublishedAsync(fixture));
    }

    // Processing checks eligibility first, so the prompt is called directly after the installation stopped being eligible.
    [Fact]
    public async Task A_link_prompt_skipped_because_the_installation_stopped_being_eligible_records_its_reason_and_calls_no_slack()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        var question = await RecordedAsync(fixture, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0"));
        await SetInstallationStateAsync(fixture, host, installation, IntegrationInstallationState.Suspended);

        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<SlackLinkPrompts>().PromptAsync(question.InboundId, installation, "U0ADA", "D0ADA", "1.0", Ct);

        Assert.Empty(slack.Calls);
        Assert.Equal(new Dictionary<Guid, IntegrationUnansweredReason>
            { [question.InboundId] = IntegrationUnansweredReason.InstallationSuspended }, await UnansweredAsync(fixture));
        await using var db = fixture.SystemDb();
        Assert.False(await db.IntegrationLinkRequests.IgnoreQueryFilters().AnyAsync(Ct));
        Assert.False(await db.IntegrationInboundReplies.IgnoreQueryFilters().AnyAsync(Ct));
    }

    private static async Task<(IntegrationInstallationState, long)> StateAsync(Corfedo.Data.Context.CorfedoDbContext db)
    {
        var stored = await db.IntegrationInstallations.AsNoTracking().SingleAsync(Ct);
        return (stored.State, stored.Revision);
    }

    // The installation revocations published to the AI API's subscription, outstanding or handled.
    private static async Task<int> PublishedAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        return await Corfedo.Testing.Hosting.Events.EventJobs.PublishedAsync(db, Corfedo.Ai.Runs.AiSubscriptions.InstallationRevoked, Ct);
    }

    // Ends a delivery as the relay does: the delivery is delivered and its session moves to the next waiting request.
    internal static async Task EndDeliveryAsync(IdentityFixture fixture, IHost host, Guid inboundId)
    {
        await using (var db = fixture.TenantDb())
        {
            var delivery = await db.IntegrationDeliveries.SingleAsync(x => x.InboundId == inboundId, Ct);
            delivery.State = IntegrationDeliveryState.Delivered;
            await db.SaveChangesAsync(Ct);
        }
        var delivered = await fixture.TenantDb().IntegrationDeliveries.AsNoTracking().SingleAsync(x => x.InboundId == inboundId, Ct);
        await host.Services.GetRequiredService<OperationInvoker>().InvokeSystemAsync(new Corfedo.Channel.Integrations.Sessions.ReleaseIntegrationSession
        {
            Session = new()
            {
                TenantId = fixture.Tenant, InstallationId = delivered.InstallationId, ChannelId = delivered.ExternalChannelId, ThreadId = delivered.ExternalThreadId
            },
            InboundId = inboundId
        }, Ct);
    }

    internal static RecordedInboundRequest Received(IntegrationInstallation installation, JsonObject @event) => new()
    {
        InboundId = Guid.NewGuid(), AppId = installation.AppId, Provider = IntegrationProviderKind.Slack, Kind = IntegrationInboundKind.Event, TenantId = installation.TenantId,
        Payload = SlackPayloads.EventCallback("A0TEST", installation.ExternalWorkspaceId, "Ev" + Guid.NewGuid().ToString("N"), @event, "U0BOT").ToJsonString()
    };

    // A request recorded as ingress records it, with the question it asks, before it is processed.
    internal static async Task<RecordedInboundRequest> RecordedAsync(IdentityFixture fixture, IntegrationInstallation installation, JsonObject @event,
        DateTimeOffset? receivedAt = null)
    {
        var message = Received(installation, @event);
        await using var db = fixture.SystemDb();
        db.IntegrationInboundRecords.Add(new()
        {
            InboundId = message.InboundId, AppId = installation.AppId, Provider = Corfedo.Data.Entities.Integrations.IntegrationProvider.Slack,
            Kind = Corfedo.Data.Entities.Integrations.IntegrationInboundKind.Event,
            DeduplicationKey = "Ev" + message.InboundId.ToString("N"), TenantId = installation.TenantId, InstallationId = installation.InstallationId,
            Question = (Corfedo.Data.Entities.Integrations.IntegrationQuestionSource?)SlackRequests.Question(JsonNode.Parse(message.Payload)!.AsObject()),
            ReceivedAt = receivedAt ?? DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(Ct);
        return message;
    }

    // Waits until the request's processing ended with its lease: claimed once, no longer due and not held.
    internal static async Task InboundEndedAsync(IHost host, Guid inboundId) =>
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () =>
            await host.Services.GetRequiredService<LeaseOperations>().ReadAsync(InboundRequestSource.Source, inboundId, Ct) is { Epoch: > 0, DueAt: null, ExpiresAt: null },
            "the request's processing to end", TimeSpan.FromSeconds(30));

    // Why each unanswered question was not answered.
    internal static async Task<Dictionary<Guid, IntegrationUnansweredReason>> UnansweredAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        return await db.IntegrationInboundUnanswered.ToDictionaryAsync(x => x.InboundId, x => x.Reason, Ct);
    }

    // An installation with a bot token the fake accepts, selecting the profile, granted every bot scope the app needs unless others are given.
    internal static async Task<IntegrationInstallation> InstallAsync(IdentityFixture fixture, IHost host, SlackFake slack, Guid profile,
        string[]? answerIn = null, Corfedo.Data.Entities.Integrations.IntegrationChannelMode mode = Corfedo.Data.Entities.Integrations.IntegrationChannelMode.Selected,
        string token = Token, Guid? app = null, string[]? scopes = null)
    {
        var installation = await IntegrationTestData.InstallAsync(fixture, profile, app: app);
        slack.AddBotToken(new SlackBotToken(token, "A0TEST", installation.ExternalWorkspaceId, "U0BOT", "B0BOT"));
        await using var db = fixture.TenantDb();
        var stored = await db.IntegrationInstallations.SingleAsync(x => x.InstallationId == installation.InstallationId, Ct);
        stored.CredentialSecretId = new SecretStorage(db, host.Services.GetRequiredService<SecretEncryption>())
            .AddTenant(fixture.Tenant, SlackInstallHandlers.BotTokenPurpose, System.Text.Encoding.UTF8.GetBytes(token));
        stored.Channels = [.. (answerIn ?? []).Select(x => new InstallationChannel { Id = x, Name = x.ToLowerInvariant() })];
        stored.ChannelMode = answerIn is null ? Corfedo.Data.Entities.Integrations.IntegrationChannelMode.Off : mode;
        stored.Scopes = scopes ?? [.. SlackManifest.BotScopes];
        (await db.SlackApps.SingleAsync(x => x.AppId == stored.AppId, Ct)).SlackAppId = "A0TEST";
        await db.SaveChangesAsync(Ct);
        return stored;
    }

    internal static async Task<Guid> ProfileAsync(IdentityFixture fixture, string name = "Default")
    {
        await using var db = fixture.TenantDb();
        using var encryption = new SecretEncryption("test", new Dictionary<string, byte[]> { ["test"] = RandomNumberGenerator.GetBytes(32) });
        var now = DateTimeOffset.UtcNow;
        var connection = new AiProviderConnection
        {
            ProviderConnectionId = Guid.NewGuid(), TenantId = fixture.Tenant, Name = name, Settings = new AnthropicProviderSettings(),
            CredentialRef = new SecretStorage(db, encryption).AddTenant(fixture.Tenant,
                AiProviderCredential.SecretPurpose(AiProviderCredentialKind.ApiKey), AiProviderCredential.Serialize(new AiProviderApiKey { Key = "key" })), CreatedAt = now
        };
        var profile = new AgentProfile { ProfileId = Guid.NewGuid(), TenantId = fixture.Tenant, Name = name, Availability = AgentProfileAvailability.AllMembers, CreatedAt = now };
        db.AddRange(connection, profile, new AgentProfileVersion
        {
            TenantId = fixture.Tenant, ProfileId = profile.ProfileId, Version = 1, ProviderConnectionId = connection.ProviderConnectionId,
            Model = "claude-haiku-5-5", CreatedByActorId = fixture.Actor, CreatedAt = now,
            Settings = new()
            {
                Tools = [.. CoreTools.ProfileTools], ModelCallBudget = 40, ToolCallsPerResponse = 16, OutputTokensPerCall = 8192, RunDeadlineSeconds = 900,
                MaximumDepth = 2, MaximumFanOut = 4, ContextThresholdPercent = 50
            }
        });
        await db.SaveChangesAsync(Ct);
        return profile.ProfileId;
    }

    private static TrustedInvocation Admin(IdentityFixture fixture) => new(AccessTransport.TestSender(), fixture.Authority);

    // The integrations process claims recorded requests from the inbound lease source.
    internal static Task<IntegrationHosts> StartAsync(IdentityFixture fixture, SlackFake slack, IReadOnlyDictionary<string, string?>? configuration = null,
        Func<IGateway, IGateway>? gateway = null, Action<Corfedo.Troupe.IRoleBuilder>? components = null,
        IReadOnlyDictionary<string, string?>? sliceConfiguration = null) =>
        IntegrationHosts.StartAsync(fixture, slack, configuration, gateway, components, sliceConfiguration);
}
