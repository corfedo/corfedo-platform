using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Slack.Inbound;
using Corfedo.Channel.Integrations.Providers;
using Corfedo.Testing.Processes;
using Corfedo.Testing.Slack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using static Corfedo.Channel.Integrations.Tests.Runs.IntegrationInboundTests;

namespace Corfedo.Channel.Integrations.Tests.Runs;

/// <summary>
/// Attempts stopped by their execution timeout are retried, and the last one gives up with its code and tells its requester; attempts stopped
/// because the process is stopping give up nothing. The attempts run directly, and each one's execution timeout expires while it waits
/// for Slack.
/// </summary>
[Trait("Category", "Integration")]
public sealed class IntegrationInboundTimeoutTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Link_prompt_updates_run_with_the_schedules_execution_timeout_and_retry_it()
    {
        var policy = Corfedo.Channel.Integrations.Links.LinkPromptUpdates.Definition.Policy;
        Assert.Equal((InboundProcessingSchedule.ExecutionTimeout, true, InboundProcessingSchedule.RetryDelays.Length + 1),
            (policy.Timeout, policy.RetryTimeouts, policy.Attempts));
    }

    [Fact]
    public async Task A_timed_out_attempt_fails_as_transient_and_the_last_one_gives_up_while_a_stopping_process_gives_up_nothing()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var installation = await InstallAsync(fixture, host, slack, await ProfileAsync(fixture));
        slack.AddUser(new("U0ADA", "ada", "Ada Lovelace", "Ada"));
        var request = await RecordedAsync(fixture, installation, SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where is the index built?", "1.0"));
        var lease = await InboundProcessing.ClaimAsync(host, request);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var last = InboundProcessingSchedule.RetryDelays.Length + 1;

        // An attempt before the last is retried after its delay, and tells nobody.
        Assert.Equal(new InboundAttempt { RetryAfter = InboundProcessingSchedule.RetryDelays[0] }, await AttemptAsync(1, lifetime));
        // A stopping process stops the attempt, even the last one.
        Assert.Equal(InboundAttempt.WasStopped, await AttemptAsync(last, new StoppingLifetime()));
        Assert.Empty(slack.Ephemerals);

        // The last attempt gives up with Corfedo's code and tells the requester.
        Assert.Equal(new InboundAttempt { FailureCode = IntegrationErrorCodes.Unexpected }, await AttemptAsync(last, lifetime));
        Assert.Equal(SlackInbound.FailedText, Assert.Single(slack.Ephemerals).Text);
        Assert.Equal(3, slack.CallsTo("users.info").Count);
        await using var check = fixture.SystemDb();
        Assert.False(await check.IntegrationInboundUnanswered.AnyAsync(Ct));

        async Task<InboundAttempt> AttemptAsync(int attempt, IHostApplicationLifetime processLifetime)
        {
            var calls = slack.CallsTo("users.info").Count;
            slack.Inject("users.info", SlackFault.Delay(TimeSpan.FromMinutes(1)));
            var timers = new FakeTimeProvider(DateTimeOffset.UtcNow);
            var handler = ActivatorUtilities.CreateInstance<InboundRequestHandler>(host.Services, processLifetime, timers);
            var running = handler.AttemptAsync(request, lease, attempt, TimeSpan.FromMilliseconds(500), Ct);
            // The timeout expires only once the attempt waits for Slack, however long its work before the call takes.
            await Eventual.UntilAsync(() => Task.FromResult(slack.CallsTo("users.info").Count > calls), "the attempt's Slack call");
            timers.Advance(TimeSpan.FromMilliseconds(500));
            return await running;
        }
    }

    private sealed class StoppingLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping { get; } = new(canceled: true);
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
