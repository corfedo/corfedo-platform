using Corfedo.Data.Entities.Ai;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Slack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Channel.Integrations.Tests.Runs.IntegrationInboundTests;
using static Corfedo.Channel.Integrations.Tests.Fixtures.RelayRuns;
using static Corfedo.Channel.Integrations.Tests.Slack.Relay.SlackRelayTests;

namespace Corfedo.Channel.Integrations.Tests.Slack.Relay;

/// <summary>Installation changes while an answer streams: the answer completes, and later runs follow the change.</summary>
[Trait("Category", "Integration")]
public sealed class SlackRelayChangeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_bot_token_replaced_during_a_streamed_answer_lets_the_answer_complete_with_the_new_token()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        var run = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));
        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await slack.WaitUntilAsync(() => slack.Streams.Count == 1);

        // A reinstall stores the token Slack returns and advances the installation's revision; Slack then rejects the old one.
        const string replacement = "xoxb-acme-2";
        slack.AddBotToken(new SlackBotToken(replacement, "A0TEST", installation.ExternalWorkspaceId, "U0BOT", "B0BOT"));
        Guid secret;
        await using (var db = fixture.TenantDb())
        {
            secret = new SecretStorage(db, host.Services.GetRequiredService<SecretEncryption>())
                .AddTenant(fixture.Tenant, SlackInstallHandlers.BotTokenPurpose, System.Text.Encoding.UTF8.GetBytes(replacement));
            await db.SaveChangesAsync(Ct);
        }
        await ChangeInstallationAsync(fixture, host, installation, stored => stored.CredentialSecretId = secret);
        slack.RevokeToken(Token);

        await AppendAsync(fixture, run, new TextDeltaEvent { StepNumber = 1, Text = " is built by the indexer." });
        await CompleteAsync(fixture, run, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, run);

        Assert.Equal("The index is built by the indexer.", Assert.Single(slack.Streams).Text);
        Assert.Equal(replacement, slack.CallsTo("chat.stopStream").Single().Token);
    }

    [Fact]
    public async Task A_profile_change_while_an_answer_streams_keeps_the_running_run_and_the_next_run_uses_the_new_profile()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartRelayAsync(fixture, slack);
        var installation = await SetUpAsync(fixture, host, slack);
        var first = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));
        await AppendAsync(fixture, first, new TextDeltaEvent { StepNumber = 1, Text = "The index" });
        await slack.WaitUntilAsync(() => slack.Streams.Count == 1);
        Guid original;
        await using (var db = fixture.TenantDb()) original = (await db.AgentRuns.SingleAsync(x => x.Id == first, Ct)).ProfileId;

        var replacement = await ProfileAsync(fixture, "Replacement");
        await ChangeInstallationAsync(fixture, host, installation, stored => stored.ProfileId = replacement);
        await AppendAsync(fixture, first, new TextDeltaEvent { StepNumber = 1, Text = " is built by the indexer." });
        await CompleteAsync(fixture, first, AgentRunOutcome.Completed);
        await DeliveredAsync(fixture, first);
        var second = await RequestAsync(fixture, host, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "And the search?", "2.0"));

        Assert.Equal("The index is built by the indexer.", slack.Streams[0].Text);
        await using var check = fixture.TenantDb();
        var runs = await check.AgentRuns.Where(x => x.Id == first || x.Id == second).ToDictionaryAsync(x => x.Id, Ct);
        Assert.Equal((original, replacement), (runs[first].ProfileId, runs[second].ProfileId));
        Assert.Equal(1, await check.AgentRunCompositions.CountAsync(x => x.RunId == first, Ct));
    }
}
