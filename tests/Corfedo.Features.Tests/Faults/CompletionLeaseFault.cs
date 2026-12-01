using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using System.Reflection;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Artifacts;

namespace Corfedo.Features.Tests.Faults;

// Test-only faults surround the real endpoint, validator and PostgreSQL transitions.
internal sealed class CompletionLeaseFault(string scenario, ForgeTestFixture forge) : Interceptor
{
    public EngineControlFixture Control { get; set; } = null!;
    public TimeProvider? Time { get; set; }
    public string? WorkerOutbox { get; set; }
    public string? RunRoot { get; set; }
    public CompleteBuildRequest? Original { get; private set; }
    public List<string> Responses { get; } = [];
    public int RenewalsAfterReport;
    public double LeaseRemainingMs { get; private set; }
    public int ConnectionsWhileQueued { get; private set; } = -1;
    public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RollbackAfterSave? _rollback;
    private bool _receiptRolledBack;
    public RollbackAfterSave Rollback => _rollback ??= new((_, _) => { _receiptRolledBack = true; return Task.CompletedTask; },
        db => scenario == "rpc-before-commit" && !_receiptRolledBack
            && db.ChangeTracker.Entries<IndexBuildAttempt>().Any(x => x.Entity.State == IndexAttemptState.Completing));

    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request, ServerCallContext context,
        UnaryServerMethod<TRequest, TResponse> continuation)
    {
        if (request is RenewBuildLeaseRequest && Original is not null) Interlocked.Increment(ref RenewalsAfterReport);
        if (request is not CompleteBuildRequest completion) return await continuation(request, context);
        try
        {
            Assert.NotNull(completion.Manifest);
            if (WorkerOutbox is not null) Assert.True(File.Exists(Pending(completion)), "The worker must retain its actual durable report until acknowledgement.");
            if (Original is not null)
            {
                Assert.Equal(Original.ToByteArray(), completion.ToByteArray());
                var replay = await continuation(request, context);
                Assert.Contains(((CompleteBuildResponse)(object)replay).Decision, new[] { CompletionDecision.Received, CompletionDecision.AlreadyAccepted });
                Responses.Add(((CompleteBuildResponse)(object)replay).Decision.ToString());
                if (scenario == "rpc-before-commit") _ = RecoverAsync();
                return replay;
            }
            Original = completion.Clone();
            var lease = await Corfedo.Features.Tests.Indexing.BuildLeaseRecords.ReadAsync(Control);
            LeaseRemainingMs = (lease.ExpiresAt!.Value - lease.ReadAt).TotalMilliseconds;
            Assert.True(LeaseRemainingMs > 0);
            if (scenario == "rpc-before-commit")
            {
                await Assert.ThrowsAsync<InjectedCommitFailure>(() => continuation(request, context));
                Assert.True(Rollback.Observed); await AssertUncommittedAsync();
                Responses.Add("Unavailable (receipt SQL saved, transaction rolled back)");
                throw new RpcException(new Status(StatusCode.Unavailable, "Injected failure before receipt commit"));
            }
            var response = await continuation(request, context);
            Assert.Equal(CompletionDecision.Received, ((CompleteBuildResponse)(object)response).Decision);
            switch (scenario)
            {
                case "queue-expiry":
                    var gate = await ValidationSlotGate.HoldAsync(Control.Artifacts.Storage);
                    var processing = Control.ProcessCompletionsAsync();
                    await gate.WaitForQueuedValidationAsync();
                    // The worker's renewals, progress reports and heartbeats briefly open product connections while validation
                    // is queued. A connection the queued completion held would persist until the gate opens, so the count must
                    // reach zero.
                    await Eventual.UntilAsync(async () => (ConnectionsWhileQueued = await OpenProductConnectionsAsync()) == 0,
                        "no product connection while validation is queued", TimeSpan.FromSeconds(5));
                    _ = RecoverQueuedAsync(gate, processing);
                    break;
                case "storage-retry": _ = RecoverStorageAsync(completion); break;
                case "worker-removed": _ = RecoverWithoutWorkerAsync(); break;
                case "rpc-after-commit":
                    await Control.ProcessCompletionsAsync(); await AssertAcceptedAsync(); await ExpireAsync();
                    Directory.Delete(Control.Artifacts.Root, recursive: true);
                    Responses.Add("Unavailable (receipt and final acceptance committed; response suppressed)");
                    Finished.TrySetResult();
                    throw new RpcException(new Status(StatusCode.Unavailable, "Injected response loss after receipt commit"));
                default: throw new InvalidOperationException("Unknown completion scenario.");
            }
            Responses.Add(((CompleteBuildResponse)(object)response).Decision.ToString());
            return response;
        }
        catch (Exception error) when (error is not RpcException) { Finished.TrySetException(error); throw; }
    }
    private async Task WaitForRetirementAsync()
    {
        if (WorkerOutbox is not null) await Eventual.UntilAsync(() => Task.FromResult(!File.Exists(Pending(Original!))),
            "worker retirement after durable receipt", TimeSpan.FromSeconds(20));
    }
    private async Task RecoverWithoutWorkerAsync()
    {
        try
        {
            await WaitForRetirementAsync();
            await File.WriteAllTextAsync(Path.Combine(RunRoot!, "receipt-ready"), "received and retired");
            await Eventual.UntilAsync(() => Task.FromResult(File.Exists(Path.Combine(RunRoot!, "worker-removed"))),
                "actual worker kill and runtime removal", TimeSpan.FromSeconds(45));
            Assert.False(Directory.Exists(Path.GetDirectoryName(WorkerOutbox)!));
            await ExpireAsync(); await Control.ProcessCompletionsAsync(); await AssertAcceptedAsync(); Finished.TrySetResult();
        }
        catch (Exception error) { Finished.TrySetException(error); }
    }
    private async Task RecoverAsync()
    {
        try { await WaitForRetirementAsync(); await Control.ProcessCompletionsAsync(); await AssertAcceptedAsync(); Finished.TrySetResult(); }
        catch (Exception error) { Finished.TrySetException(error); }
    }
    private async Task RecoverQueuedAsync(ValidationSlotGate gate, Task processing)
    {
        try { await WaitForRetirementAsync(); await ExpireAsync(); gate.Release(); await processing; await AssertAcceptedAsync(); Finished.TrySetResult(); }
        catch (Exception error) { Finished.TrySetException(error); }
        finally { gate.Dispose(); }
    }
    private async Task RecoverStorageAsync(CompleteBuildRequest completion)
    {
        var path = Control.Artifacts.Source(completion.Manifest);
        try
        {
            File.Move(path, path + ".withheld");
            try { await Control.ProcessCompletionsAsync(); }
            finally { File.Move(path + ".withheld", path); }
            await using (var db = forge.Identity.TenantDb())
            {
                var attempt = await db.IndexBuildAttempts.AsNoTracking().SingleAsync();
                Assert.Equal(IndexAttemptState.Completing, attempt.State); Assert.Equal(1, attempt.ValidationFailureCount);
                Assert.True(attempt.CompletionCapacityHeld);
            }
            await WaitForRetirementAsync(); await ExpireAsync();
            await Corfedo.Features.Tests.Indexing.ValidationClaims.DueAsync(Control);
            await Control.ProcessCompletionsAsync(); await AssertAcceptedAsync(); Finished.TrySetResult();
        }
        catch (Exception error) { Finished.TrySetException(error); }
    }

    public string Pending(CompleteBuildRequest request) => Path.Combine(WorkerOutbox!, EngineGuid.FromBytes(request.CompletionId).ToString("D") + ".pending");
    private async Task<int> OpenProductConnectionsAsync()
    {
        var tag = new Npgsql.NpgsqlConnectionStringBuilder(forge.Observation.ConnectionString).ApplicationName;
        await using var db = forge.Identity.TenantDb();
        return await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND application_name = {tag}").SingleAsync();
    }
    // Controlled database history fault; this is not a naturally elapsed 60-second lease.
    private Task ExpireAsync() => Corfedo.Features.Tests.Indexing.BuildLeaseRecords.ExpireAsync(Control, CancellationToken.None);
    public async Task AssertUncommittedAsync()
    {
        await using var db = forge.Identity.TenantDb();
        Assert.Equal(IndexBuildState.Running, (await db.IndexBuilds.SingleAsync()).State);
        Assert.Null((await db.IndexBuildAttempts.SingleAsync()).CompletionId);
        Assert.Empty(await db.IndexArtifacts.ToArrayAsync());
        Assert.Empty(await db.RepositoryPublications.ToArrayAsync());
        Assert.Empty(await db.DependencyProjections.ToArrayAsync());
        Assert.Empty(await db.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync());
        Assert.Equal(0, await WorkCountAsync());
    }
    public async Task AssertAcceptedAsync()
    {
        await using var db = forge.Identity.TenantDb();
        var build = await db.IndexBuilds.SingleAsync(); var attempt = await db.IndexBuildAttempts.SingleAsync();
        Assert.Equal(IndexBuildState.Accepted, build.State);
        Assert.Equal(IndexAttemptState.Accepted, attempt.State);
        Assert.Equal(EngineGuid.FromBytes(Original!.CompletionId), attempt.CompletionId);
        Assert.NotEmpty(await db.IndexArtifacts.ToArrayAsync());
        Assert.Equal(build.BuildId, (await db.RepositoryPublications.SingleAsync()).TargetBuildId);
        Assert.Null((await db.RepositoryPublications.SingleAsync()).ServingBuildId);
        Assert.Equal(build.BuildId, (await db.DependencyProjections.SingleAsync()).DesiredBuildId);
        Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync());
        await Eventual.UntilAsync(async () => await WorkCountAsync() == 1, "one accepted-build event job", TimeSpan.FromSeconds(15));
    }
    private async Task<int> WorkCountAsync()
    {
        await using var db = forge.Identity.TenantDb();
        return await Corfedo.Testing.Hosting.Events.EventJobs.PublishedAsync(db, Corfedo.Features.Fleet.Reconciliation.FleetSubscriptions.BuildAccepted);
    }
}

// No production hook: hold the actual two-slot semaphore and observe its waiter list.
// This deliberately fails if the pinned .NET runtime or storage implementation changes.
internal sealed class ValidationSlotGate : IDisposable
{
    private readonly SemaphoreSlim _slots;
    private readonly FieldInfo _waiters;
    private bool _held = true;
    private ValidationSlotGate(EngineArtifactStorage storage)
    {
        _slots = (SemaphoreSlim)(typeof(EngineArtifactStorage).GetField("_validationSlots", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Validation semaphore changed.")).GetValue(storage)!;
        _waiters = typeof(SemaphoreSlim).GetField("m_asyncHead", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Runtime semaphore waiter field changed.");
    }
    public static async Task<ValidationSlotGate> HoldAsync(EngineArtifactStorage storage)
    {
        var gate = new ValidationSlotGate(storage);
        Assert.True(await gate._slots.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await gate._slots.WaitAsync(TimeSpan.FromSeconds(5)));
        return gate;
    }
    public Task WaitForQueuedValidationAsync() => Eventual.UntilAsync(() => Task.FromResult(_waiters.GetValue(_slots) is not null),
        "completion queued on production validation semaphore", TimeSpan.FromSeconds(10));
    public void Release() { if (_held) { _held = false; _slots.Release(2); } }
    public void Dispose() => Release();
}
