using System.Collections.Concurrent;
using Corfedo.Ai.Journal;
using Corfedo.Ai.Runs;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Ai.Tests.Journal;

/// <summary>Journal wake signals, sent in the appending transaction through Corfedo Work.</summary>
[Trait("Category", "Integration")]
public sealed class RunEventSignalTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A signal is delivered when its transaction commits and never after a rollback. The rolled-back signal is recorded first, so a batch that
    // delivers the committed one has already decided on it.
    [Fact]
    public async Task A_rolled_back_append_wakes_no_reader()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var work = host.Services.GetRequiredService<AgentRunWork>();
        var received = new Recorder();
        using var subscription = host.Services.GetRequiredService<IWorkSignals>().Subscribe(RunEventSignals.Topic, received);
        await Eventual.UntilAsync(() => Task.FromResult(Volatile.Read(ref received.Resyncs) > 0), "listening for run events");

        var (rolledBack, committed) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var db = fixture.TenantDb())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            await work.WakeReadersAsync(db, rolledBack, Ct);
            await transaction.RollbackAsync(Ct);
        }
        await using (var db = fixture.TenantDb())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            await work.WakeReadersAsync(db, committed, Ct);
            await transaction.CommitAsync(Ct);
        }
        await Eventual.UntilAsync(() => Task.FromResult(received.Keys.Contains(committed.ToString())), "the committed run's signal");
        Assert.DoesNotContain(rolledBack.ToString(), received.Keys);
    }

    private sealed class Recorder : ISignalSubscriber
    {
        public int Resyncs;
        public ConcurrentQueue<string> Keys { get; } = new();

        public void Received(string key) => Keys.Enqueue(key);

        public void Resync() => Interlocked.Increment(ref Resyncs);
    }
}
