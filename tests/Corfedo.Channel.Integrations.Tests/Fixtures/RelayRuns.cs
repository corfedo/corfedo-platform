using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Testing.Identity;
using Corfedo.Work;
using Corfedo.Work.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Channel.Integrations.Tests.Fixtures;

/// <summary>
/// What relay tests of every provider share: the relay policy they run with, the run's journal and transcript written as an executor writes
/// them, its evidence, the delivery's lease and how the delivery ended.
/// </summary>
internal static class RelayRuns
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static readonly IntegrationRelayOptions RelayPolicy = new()
    {
        Lease = TimeSpan.FromSeconds(2), Progress = TimeSpan.FromMilliseconds(500), Poll = TimeSpan.FromMilliseconds(100)
    };

    /// <summary>The delivery lease source of the host: the registered one where a relay runs, since claims there must use it, and otherwise the definition the model maps.</summary>
    internal static LeaseSource<Guid> DeliverySource(IHost host) =>
        host.Services.GetRequiredService<LeaseRegistry>().Sources.OfType<LeaseSourceRegistration<Guid>>().Select(x => x.Source)
            .SingleOrDefault(x => x.Name == IntegrationDeliveryLeases.Name) ?? IntegrationDeliveryLeases.Source;

    /// <summary>The delivery's Corfedo Work lease fields; its times are the database's, read at <see cref="LeaseRecord.ReadAt"/>.</summary>
    internal static async Task<LeaseRecord> DeliveryLeaseAsync(IHost host, Guid run) =>
        await host.Services.GetRequiredService<LeaseOperations>().ReadAsync(DeliverySource(host), run, Ct)
        ?? throw new InvalidOperationException($"The delivery of run {run} has no record.");

    // Another relay claimed the delivery at epoch 1, and its lease expired; the delivery stays due.
    internal static async Task ExpiredLeaseAsync(IHost host, Guid run)
    {
        var claimed = await host.Services.GetRequiredService<LeaseOperations>().ClaimAsync(DeliverySource(host), run, Ct, OwnerId.New());
        Assert.Equal(1L, claimed!.Lease.Epoch);
        await ExpireDeliveryAsync(host, run);
    }

    // Ages the delivery's held lease so that it expired a second ago.
    internal static async Task ExpireDeliveryAsync(IHost host, Guid run)
    {
        var lease = await DeliveryLeaseAsync(host, run);
        Assert.True(await new RecordAgeing(host.Services.GetRequiredService<IWorkStore>())
            .AgeAsync(DeliverySource(host), run, lease.ExpiresAt!.Value - lease.ReadAt + TimeSpan.FromSeconds(1), Ct));
    }

    // An executor's lease on an agent instance, long enough to outlast a test.
    private static readonly LeaseSource<Guid> ExecutorLeases = AgentInstanceLeases.Define(new() { Duration = TimeSpan.FromMinutes(5) });

    /// <summary>
    /// An executor holds the run's root agent: the instance is running, and a new owner claims it in the transaction that makes it due, so
    /// nothing else claims it first.
    /// </summary>
    internal static async Task RunningAsync(IdentityFixture fixture, IHost host, Guid run)
    {
        var leases = host.Services.GetRequiredService<LeaseOperations>();
        await using var db = fixture.TenantDb();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        var root = await db.AgentInstances.SingleAsync(x => x.RunId == run && x.ParentInvocationId == null, Ct);
        root.State = AgentInstanceState.Running;
        await db.SaveChangesAsync(Ct);
        Assert.True(await leases.ScheduleAsync(db.Database.WorkTransaction(), ExecutorLeases, root.AgentInstanceId, Due.Now, cancellationToken: Ct));
        Assert.Single(await leases.ClaimAsync(db.Database.WorkTransaction(), ExecutorLeases, [root.AgentInstanceId], 1, Ct, OwnerId.New()));
        await transaction.CommitAsync(Ct);
    }

    internal static string Words(int length) => string.Concat(Enumerable.Repeat("word ", length / 5 + 1))[..length].TrimEnd();

    internal static async Task<Guid> RootAsync(IdentityFixture fixture, Guid run)
    {
        await using var db = fixture.TenantDb();
        return await db.AgentInstances.Where(x => x.RunId == run && x.ParentInvocationId == null).Select(x => x.AgentInstanceId).SingleAsync(Ct);
    }

    // Appends journal events as an executor does: in one transaction under the run's last sequence, with the tool calls they start and end.
    // Readers find them through the journal poll, every 50 ms in these hosts, without a wake signal. A reader's snapshot then shows the same tool calls whether it is read before or after the events. A started call belongs
    // to the step completed with it, or else to the step of the run's latest call.
    internal static async Task AppendAsync(IdentityFixture fixture, Guid run, params AgentEventPayload[] events)
    {
        await using var db = fixture.TenantDb();
        var row = await db.AgentRuns.SingleAsync(x => x.Id == run, Ct);
        var calls = await db.ToolInvocations.Where(x => x.RunId == run).ToListAsync(Ct);
        var step = events.OfType<StepCompletedEvent>().LastOrDefault()?.StepNumber ?? calls.OrderBy(x => x.StartedAt).LastOrDefault()?.StepNumber ?? 1;
        var now = DateTimeOffset.UtcNow;
        foreach (var payload in events)
        {
            db.AgentStreamEvents.Add(new()
            {
                TenantId = row.TenantId, RunId = run, Sequence = ++row.LastEventSequence, ExecutionVersion = 0, CreatedAt = now, Payload = payload
            });
            if (payload is ToolStartedEvent started)
            {
                var call = new ToolInvocation
                {
                    ToolInvocationId = started.ToolInvocationId, TenantId = row.TenantId, RunId = run, AgentInstanceId = started.AgentInstanceId,
                    StepNumber = step, Ordinal = calls.Count(x => x.StepNumber == step), Name = started.Name, Kind = ToolInvocationKind.Core,
                    State = ToolInvocationState.Started, StartedAt = now
                };
                calls.Add(call);
                db.ToolInvocations.Add(call);
            }
            else if (payload is ToolCompletedEvent completed && calls.SingleOrDefault(x => x.ToolInvocationId == completed.ToolInvocationId) is { } call)
                (call.State, call.ErrorCode, call.ResultCount, call.CompletedAt) =
                    (completed.ErrorCode is null ? ToolInvocationState.Completed : ToolInvocationState.Failed, completed.ErrorCode, completed.ResultCount, now);
        }
        await db.SaveChangesAsync(Ct);
    }

    // Ends the run as an executor does: the root's text of each step is committed to the transcript, which the conversation read answers from.
    internal static async Task CompleteAsync(IdentityFixture fixture, Guid run, AgentRunOutcome outcome, string? failureCategory = null)
    {
        await using (var db = fixture.TenantDb())
        {
            var row = await db.AgentRuns.SingleAsync(x => x.Id == run, Ct);
            (row.Outcome, row.FailureCategory, row.CompletedAt) = (outcome, failureCategory, DateTimeOffset.UtcNow);
            var root = await db.AgentInstances.Where(x => x.RunId == run && x.ParentInvocationId == null).Select(x => x.AgentInstanceId).SingleAsync(Ct);
            var deltas = (await db.AgentStreamEvents.Where(x => x.RunId == run).OrderBy(x => x.Sequence).ToListAsync(Ct)).Select(x => x.Payload).OfType<TextDeltaEvent>();
            var ordinal = await db.AgentTranscript.Where(x => x.AgentInstanceId == root).MaxAsync(x => (int?)x.Ordinal, Ct) ?? 0;
            foreach (var step in deltas.GroupBy(x => x.StepNumber))
                db.AgentTranscript.Add(new TranscriptAssistantText
                {
                    TenantId = row.TenantId, RunId = run, AgentInstanceId = root, Ordinal = ++ordinal, StepNumber = step.Key,
                    Text = string.Concat(step.Select(x => x.Text)), CreatedAt = DateTimeOffset.UtcNow
                });
            await db.SaveChangesAsync(Ct);
        }
        await AppendAsync(fixture, run, new RunStateChangedEvent { Status = AgentRunStatus.Terminal, Outcome = outcome },
            new RunCompletedEvent { Outcome = outcome, FailureCategory = failureCategory });
    }

    // Records a file the run's tools returned as evidence c{ordinal} of its conversation, cited by the run's answer.
    internal static async Task CiteAsync(IdentityFixture fixture, Guid run, int ordinal, string path, int start, int end)
    {
        await using var db = fixture.TenantDb();
        var row = await db.AgentRuns.SingleAsync(x => x.Id == run, Ct);
        db.ConversationEvidence.Add(new()
        {
            TenantId = row.TenantId, ConversationId = row.ConversationId, Ordinal = ordinal, Kind = EvidenceKind.Source, RepositoryId = 4242, Revision = "abc1234",
            Path = path, LineCount = 100
        });
        db.EvidenceCitations.Add(new()
        {
            TenantId = row.TenantId, ConversationId = row.ConversationId, RunId = run, Number = 0, Ordinal = ordinal, StartLine = start, EndLine = end
        });
        await db.SaveChangesAsync(Ct);
    }

    // What the run's delivered end showed its reader.
    internal static async Task<(bool, IntegrationRunEnding)> ShownAsync(IdentityFixture fixture, Guid run)
    {
        await using var db = fixture.TenantDb();
        var delivery = await db.IntegrationDeliveries.AsNoTracking().SingleAsync(x => x.RunId == run, Ct);
        return (Assert.NotNull(delivery.Answered), Assert.NotNull(delivery.RunEnding));
    }

    internal static Task DeliveredAsync(IdentityFixture fixture, Guid run) => EndedAsync(fixture, run, IntegrationDeliveryState.Delivered);

    internal static async Task EndedAsync(IdentityFixture fixture, Guid run, IntegrationDeliveryState state)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(20); DateTime.UtcNow < deadline; await Task.Delay(50, Ct))
        {
            await using var db = fixture.TenantDb();
            if (await db.IntegrationDeliveries.AnyAsync(x => x.RunId == run && x.State == state, Ct)) return;
        }
        Assert.Fail($"The delivery of run {run} did not end.");
    }
}
