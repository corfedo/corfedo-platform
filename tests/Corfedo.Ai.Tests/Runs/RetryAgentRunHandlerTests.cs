using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Tests.Runs;

[Trait("Category", "Integration")]
public sealed class RetryAgentRunHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_retry_starts_another_run_for_the_message_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var request = new StartAgentRunRequest { ClientMessageId = Guid.NewGuid(), Text = "Where is the index built?", ProfileId = seeded.Profile };
        var first = await ExecutionTestHost.Invoke(host, request, fixture.Authority);
        var retry = new RetryAgentRunRequest { RunId = first.RunId!.Value, ProfileId = seeded.Profile };
        Assert.Equal(StartAgentRunOutcome.ConversationBusy, (await ExecutionTestHost.Invoke(host, retry, fixture.Authority)).Outcome);
        await EndAsync(fixture);

        var retried = await ExecutionTestHost.Invoke(host, retry, fixture.Authority);
        Assert.Equal(StartAgentRunOutcome.Started, retried.Outcome);
        Assert.NotEqual(first.RunId, retried.RunId);
        // Repeating the retry, or the start with the same client message ID, returns the new run.
        Assert.Equal(retried.RunId, (await ExecutionTestHost.Invoke(host, retry, fixture.Authority)).RunId);
        Assert.Equal(retried.RunId, (await ExecutionTestHost.Invoke(host, request, fixture.Authority)).RunId);

        await using var db = fixture.TenantDb();
        Assert.Equal(2, await db.AgentRuns.CountAsync(Ct));
        Assert.Equal((1, 1), (await db.ConversationMessages.CountAsync(Ct), (await db.Conversations.SingleAsync(Ct)).MessageCount));
        var transcript = await db.AgentTranscript.Where(x => x.RunId == retried.RunId).OrderBy(x => x.Ordinal).ToArrayAsync(Ct);
        Assert.Equal(2, transcript.Length);
        Assert.DoesNotContain("<since_previous_message>", Assert.IsType<TranscriptRuntimeNote>(transcript[0]).Text, StringComparison.Ordinal);
        Assert.Equal("Where is the index built?", Assert.IsType<TranscriptUserInput>(transcript[1]).Text);
        Assert.Equal(2, await db.AuditEvents.CountAsync(x => x.Action == "ai.run.started", Ct));
    }

    // A retry runs with the profile chosen for the next message; the message keeps the profile it was sent with.
    [Fact]
    public async Task A_retry_uses_the_profile_it_names_and_the_conversation_shows_each_runs_profile()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var other = await AiTestData.SeedAsync(fixture, name: "Other");
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var first = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        await EndAsync(fixture);

        var retried = await ExecutionTestHost.Invoke(host, new RetryAgentRunRequest { RunId = first.RunId!.Value, ProfileId = other.Profile }, fixture.Authority);
        Assert.Equal(StartAgentRunOutcome.Started, retried.Outcome);
        var read = await ExecutionTestHost.Invoke(host, new GetConversationRequest { ConversationId = first.ConversationId!.Value }, fixture.Authority);
        var message = Assert.Single(read.Messages);
        Assert.Equal(seeded.Profile, message.ProfileId);
        Assert.Equal([(first.RunId.Value, seeded.Profile, "Default"), (retried.RunId!.Value, other.Profile, "Other")],
            message.Runs.OrderBy(x => x.CreatedAt).Select(x => (x.RunId, x.ProfileId, x.ProfileName)));
    }

    [Fact]
    public async Task Only_the_latest_message_is_retried_and_its_earlier_runs_are_not_history()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var first = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: "First question");
        await EndAsync(fixture);
        var second = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: "Second question", conversation: first.ConversationId);
        await EndAsync(fixture);

        var earlier = await Assert.ThrowsAsync<OperationFailure>(() =>
            ExecutionTestHost.Invoke(host, new RetryAgentRunRequest { RunId = first.RunId!.Value, ProfileId = seeded.Profile }, fixture.Authority));
        Assert.Equal(FailureCode.Conflict, earlier.Code);
        var other = await Assert.ThrowsAsync<OperationFailure>(() => ExecutionTestHost.Invoke(host, new RetryAgentRunRequest { RunId = second.RunId!.Value, ProfileId = seeded.Profile },
            fixture.Authority with { ActorId = fixture.OtherActor }));
        Assert.Equal((FailureCode.NotFound, "The run does not exist."), (other.Code, other.Message));

        var retried = await ExecutionTestHost.Invoke(host, new RetryAgentRunRequest { RunId = second.RunId!.Value, ProfileId = seeded.Profile }, fixture.Authority);
        await using var db = fixture.TenantDb();
        // The retry replays the first message's run, not the run it retries.
        var inputs = await db.AgentTranscript.OfType<TranscriptUserInput>().Where(x => x.RunId == retried.RunId).OrderBy(x => x.Ordinal)
            .Select(x => x.Text).ToArrayAsync(Ct);
        Assert.Equal(["First question", "Second question"], inputs);
        var context = await db.AgentTranscript.OfType<TranscriptRuntimeNote>().Where(x => x.RunId == retried.RunId).OrderBy(x => x.Ordinal)
            .Select(x => x.Text).LastAsync(Ct);
        Assert.Contains("<since_previous_message>", context, StringComparison.Ordinal);
    }

    // A retry waiting for the AI configuration lock holds no conversation lock, as a start waiting there does not.
    [Fact]
    public async Task A_retry_takes_the_configuration_lock_before_the_conversation()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var first = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        await EndAsync(fixture);

        Task<RetryAgentRunResponse> retry;
        await using (var blocker = fixture.TenantDb())
        await using (var transaction = await blocker.Database.BeginTransactionAsync(Ct))
        {
            var key = "ai-configuration:" + fixture.Tenant.ToString("N");
            await blocker.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", Ct);
            retry = ExecutionTestHost.Invoke(host, new RetryAgentRunRequest { RunId = first.RunId!.Value, ProfileId = seeded.Profile }, fixture.Authority);
            await Eventual.UntilAsync(async () => await WaitingAsync(fixture) > 0, "a blocked retry", TimeSpan.FromSeconds(30));

            await using var other = fixture.TenantDb();
            await using var otherTransaction = await other.Database.BeginTransactionAsync(Ct);
            await other.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM ai.conversations WHERE \"ConversationId\" = {first.ConversationId} FOR UPDATE NOWAIT", Ct);
        }
        Assert.Equal(StartAgentRunOutcome.Started, (await retry.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Outcome);
    }

    private static async Task<int> WaitingAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        return await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE NOT granted").SingleAsync(Ct);
    }

    // Ends every open run as completed, as an executor would.
    private static async Task EndAsync(IdentityFixture fixture)
    {
        await using var db = fixture.TenantDb();
        await db.AgentRuns.Where(x => x.Outcome == null)
            .ExecuteUpdateAsync(x => x.SetProperty(r => r.Outcome, AgentRunOutcome.Completed).SetProperty(r => r.CompletedAt, DateTimeOffset.UtcNow), Ct);
    }
}
