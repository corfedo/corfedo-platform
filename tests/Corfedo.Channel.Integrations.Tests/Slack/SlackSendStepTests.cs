using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Runs;
using Corfedo.Channel.Integrations.Sends;
using Corfedo.Channel.Integrations.Slack.Inbound;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Slack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static Corfedo.Channel.Integrations.Tests.Runs.IntegrationInboundTests;

namespace Corfedo.Channel.Integrations.Tests.Slack;

/// <summary>
/// The delivery of the messages an inbound Slack request sends (<see cref="SendSteps"/>): a link prompt at least once, its pointer in the
/// channel and the message that the request could not be answered at most once.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SlackSendStepTests
{
    private const string Post = "chat.postMessage", Ephemeral = "chat.postEphemeral";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_pointer_slack_rate_limits_once_is_sent_again_in_place_and_its_prompt_is_sent_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var mention = await ChannelMentionAsync(fixture, host, slack);
        slack.Inject(Ephemeral, SlackFault.RateLimited(TimeSpan.FromSeconds(1)));

        await host.ProcessAsync(mention);

        // The sends are the prompt in the direct message, the rate limited pointer and the pointer.
        var prompt = Assert.Single(slack.Messages);
        Assert.Equal("D0ADA", prompt.Channel);
        Assert.Single(slack.CallsTo(Post));
        Assert.Equal(2, slack.CallsTo(Ephemeral).Count);
        var pointer = Assert.Single(slack.Ephemerals);
        Assert.Equal(("C0GEN", "U0ADA"), (pointer.Channel, pointer.User));
        Assert.StartsWith(SlackLinkPrompts.PointerText, pointer.Text, StringComparison.Ordinal);
        Assert.Equal([(mention.InboundId, prompt.Ts)], await PromptedAsync(fixture));
        Assert.Equal([(mention.InboundId, SendSteps.PromptPointer)], await SendClaimsAsync(fixture));

        // The request processed again finds its prompt recorded and sends nothing.
        await host.ProcessAsync(mention);
        Assert.Single(slack.CallsTo(Post));
        Assert.Equal(2, slack.CallsTo(Ephemeral).Count);
    }

    // Slack asks for a pause of one second each time and is tried three times; a pause over five seconds is not waited for.
    [Theory]
    [InlineData(1, 3)]
    [InlineData(6, 1)]
    public async Task A_pointer_slack_keeps_rate_limiting_or_delays_too_long_is_dropped_and_the_attempt_does_not_fail(int retryAfterSeconds, int pointerCalls)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var mention = await ChannelMentionAsync(fixture, host, slack);
        slack.Inject(Ephemeral, SlackFault.RateLimited(TimeSpan.FromSeconds(retryAfterSeconds)), times: 3);

        await host.ProcessAsync(mention);

        var prompt = Assert.Single(slack.Messages);
        Assert.Single(slack.CallsTo(Post));
        Assert.Equal(pointerCalls, slack.CallsTo(Ephemeral).Count);
        Assert.Empty(slack.Ephemerals);
        Assert.Equal([(mention.InboundId, prompt.Ts)], await PromptedAsync(fixture));
        Assert.Empty(await SendClaimsAsync(fixture));
    }

    [Fact]
    public async Task The_message_that_a_request_could_not_be_answered_is_sent_once_per_request()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var question = await DirectQuestionAsync(fixture, host, slack);
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        await runs.FailedAsync(question, new InvalidOperationException("Processing gave up."), Ct);
        await runs.FailedAsync(question, new InvalidOperationException("Processing gave up."), Ct);

        Assert.Equal([("D0ADA", "U0ADA", SlackInbound.FailedText)], slack.Ephemerals.Select(x => (x.Channel, x.User, x.Text)));
        Assert.Single(slack.CallsTo(Ephemeral));
        Assert.Equal([(question.InboundId, SendSteps.Failed)], await SendClaimsAsync(fixture));
    }

    [Fact]
    public async Task The_message_that_a_request_could_not_be_answered_is_not_sent_again_after_its_response_never_arrived()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var question = await DirectQuestionAsync(fixture, host, slack);
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        // Slack takes the message and its response is lost: the sender does not know the outcome.
        slack.Inject(Ephemeral, SlackFault.DropResponse);
        await runs.FailedAsync(question, new InvalidOperationException("Processing gave up."), Ct);
        await runs.FailedAsync(question, new InvalidOperationException("Processing gave up."), Ct);

        Assert.Single(slack.CallsTo(Ephemeral));
        Assert.Equal([(question.InboundId, SendSteps.Failed)], await SendClaimsAsync(fixture));
    }

    [Fact]
    public async Task The_message_that_a_request_could_not_be_answered_is_sent_by_a_later_call_after_slack_refused_it()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var question = await DirectQuestionAsync(fixture, host, slack);
        var runs = host.Services.GetRequiredService<IntegrationRuns>();

        // Slack answers that it did not take the message, which removes the claim.
        slack.Inject(Ephemeral, SlackFault.Error("channel_not_found"));
        await runs.FailedAsync(question, new InvalidOperationException("Processing gave up."), Ct);
        Assert.Empty(slack.Ephemerals);
        Assert.Empty(await SendClaimsAsync(fixture));

        await runs.FailedAsync(question, new InvalidOperationException("Processing gave up."), Ct);
        Assert.Equal([SlackInbound.FailedText], slack.Ephemerals.Select(x => x.Text));
        Assert.Equal([(question.InboundId, SendSteps.Failed)], await SendClaimsAsync(fixture));
    }

    /// <summary>The claims of the tenant's at-most-once sends: the owner's ID and the send step.</summary>
    internal static async Task<List<(Guid OwnerId, string Step)>> SendClaimsAsync(IdentityFixture fixture)
    {
        await using var db = fixture.TenantDb();
        return [.. (await db.IntegrationSends.AsNoTracking().ToListAsync(Ct)).Select(x => (x.OwnerId, x.Step))];
    }

    // Ada's mention in a channel the installation answers in. Ada has no link, so the prompt goes to the app's direct message with Ada and a
    // pointer to it goes to the channel.
    private static async Task<RecordedInboundRequest> ChannelMentionAsync(IdentityFixture fixture, IHost host, SlackFake slack)
    {
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture), answerIn: ["C0GEN"]);
        slack.AddUser(new("U0ADA", "ada", "Ada Lovelace"));
        return Received(installation, SlackPayloads.AppMention("C0GEN", "U0ADA", "<@U0BOT> who calls the indexer?", "1.0"));
    }

    // Ada's question in the app's direct message, recorded as ingress records it.
    private static async Task<RecordedInboundRequest> DirectQuestionAsync(IdentityFixture fixture, IHost host, SlackFake slack)
    {
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        return await RecordedAsync(fixture, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));
    }

    // The requests whose link prompt is recorded, each with the prompt's message and only when the prompt is recorded as the request's reply.
    private static async Task<List<(Guid RequestId, string PromptMessageId)>> PromptedAsync(IdentityFixture fixture)
    {
        await using var db = fixture.TenantDb();
        var replied = await db.IntegrationInboundReplies.Where(x => x.Reason == Data.Entities.Integrations.IntegrationReplyReason.LinkPrompt)
            .Select(x => x.InboundId).ToListAsync(Ct);
        return [.. (await db.IntegrationLinkRequests.AsNoTracking().ToListAsync(Ct)).Where(x => replied.Contains(x.RequestId))
            .Select(x => (x.RequestId, x.PromptMessageId))];
    }
}
