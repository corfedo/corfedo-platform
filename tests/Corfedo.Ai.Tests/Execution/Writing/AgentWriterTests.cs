using Corfedo.Ai.Execution.Admission;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Ai.Tests.Execution.Writing;

[Trait("Category", "Integration")]
public sealed class AgentWriterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Many small deltas coalesce into few events, flushed before the step that follows them; a flush waits for the commit.
    [Fact]
    public async Task Deltas_coalesce_and_flush_before_the_next_write_in_order()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        Guid instance;
        await using (var db = fixture.TenantDb()) instance = await db.AgentInstances.Select(x => x.AgentInstanceId).SingleAsync(Ct);
        var claim = (await ExecutionTestHost.ClaimAsync(host, fixture, instance))!;
        var call = await ExecutionTestHost.System(host, new AdmitModelCall
        {
            Fence = claim.Fence, StepNumber = 1, Model = claim.Model, ProviderConnectionId = seeded.Connection, EstimatedInputTokens = 1000, MaximumOutputTokens = 1000
        });

        var options = ExecutionTestHost.Fast with { DeltaFlush = TimeSpan.FromSeconds(10), DeltaFlushBytes = 1_000 };
        AgentWriteResult? stopped = null;
        await using (var writer = new AgentWriter(host.Services.GetRequiredService<OperationInvoker>(), claim.Fence, options, TimeProvider.System, x => stopped = x))
        {
            for (var index = 0; index < 300; index++) await writer.WriteAsync(new AgentTextWrite { StepNumber = 1, Text = "0123456789" }, Ct);
            await writer.WriteAsync(new AgentStepWrite { CallId = call.CallId, StepNumber = 1, Content = [new AgentStepText { Text = new string('x', 10) }], Finish = AgentStepFinish.Stop }, Ct);
            await writer.FlushAsync(Ct);
        }
        Assert.Null(stopped);

        await using (var db = fixture.TenantDb())
        {
            var events = await db.AgentStreamEvents.Where(x => x.Sequence > 3).OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct);
            var deltas = events.TakeWhile(x => x is TextDeltaEvent).Cast<TextDeltaEvent>().ToArray();
            // 3,000 bytes at a 1,000-byte threshold: at most a few batches, never one event per delta.
            Assert.InRange(deltas.Length, 1, 6);
            Assert.Equal(string.Concat(Enumerable.Repeat("0123456789", 300)), string.Concat(deltas.Select(x => x.Text)));
            Assert.IsType<StepCompletedEvent>(Assert.Single(events.Skip(deltas.Length)));
            Assert.Equal(ModelCallState.Settled, (await db.ModelCalls.SingleAsync(Ct)).State);
        }
    }
}
