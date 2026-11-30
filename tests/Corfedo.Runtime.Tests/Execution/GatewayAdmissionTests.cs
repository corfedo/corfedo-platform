using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Security;
using Microsoft.Extensions.DependencyInjection;
using MessagePack;

namespace Corfedo.Runtime.Tests.Execution;

[Operation("test.held", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[MessagePackObject]
public sealed record HeldRequest : IOperation<HeldResponse>;
[MessagePackObject]
public sealed record HeldResponse;

[Operation("test.held_read", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[ReadAdmitted]
[MessagePackObject]
public sealed record HeldReadRequest : IOperation<HeldReadResponse>;
[MessagePackObject]
public sealed record HeldReadResponse;

/// <summary>Holds every entered handler until released and counts the handlers running at once.</summary>
public sealed class HeldGate
{
    private int _running;
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Entered;
    public int Running => Volatile.Read(ref _running);
    public int MaximumRunning;

    public async Task HoldAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Entered);
        var running = Interlocked.Increment(ref _running);
        int seen;
        while ((seen = Volatile.Read(ref MaximumRunning)) < running && Interlocked.CompareExchange(ref MaximumRunning, running, seen) != seen) { }
        try { await Release.Task.WaitAsync(cancellationToken); }
        finally { Interlocked.Decrement(ref _running); }
    }
}
public sealed class HeldHandler(HeldGate gate, OperationAccess access) : IOperationHandler<HeldRequest, HeldResponse>
{
    public async ValueTask<HeldResponse> Handle(HeldRequest operation, CancellationToken ct) { access.RecordActor(); await gate.HoldAsync(ct); return new(); }
}
public sealed class HeldReadHandler(OperationAccess access) : IOperationHandler<HeldReadRequest, HeldReadResponse>
{
    public ValueTask<HeldReadResponse> Handle(HeldReadRequest operation, CancellationToken ct) { access.RecordActor(); return ValueTask.FromResult(new HeldReadResponse()); }
}

[Trait("Category", "Unit")]
public sealed class GatewayAdmissionTests
{
    private static readonly InvocationCaller Browser = new(PlatformRole.Web, AssertionKind.Direct, ChannelSet.Browser);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TrustedInvocation Invocation(TimeSpan? lifetime = null) => new(Browser, new()
    {
        Selection = ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = DelegatedPermissions.ActiveAll,
        ValidUntil = DateTimeOffset.UtcNow.Add(lifetime ?? TimeSpan.FromSeconds(30)), ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(),
        Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser }
    });

    private static (Microsoft.Extensions.Hosting.IHost Host, OperationInvoker Invoker, HeldGate Gate) Host()
    {
        var host = InvokerServices.Build(new([PlatformRole.Gateway]), new GatewayAdmission(1));
        return (host, host.Services.GetRequiredService<OperationInvoker>(), host.Services.GetRequiredService<HeldGate>());
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10, Ct);
        Assert.True(condition());
    }

    [Fact]
    public async Task Limits_follow_processors_and_the_product_connections()
    {
        await using var small = Pools(DatabasePools.MinimumProduct);
        var admission = GatewayAdmission.For(small);
        Assert.Equal((Math.Min(DatabasePools.MinimumProduct, 2 * Environment.ProcessorCount), 8 * admission.Active), (admission.Active, admission.Queue));
        await using var large = Pools(10_000);
        Assert.Equal(2 * Environment.ProcessorCount, GatewayAdmission.For(large).Active);
    }

    private static DatabasePools Pools(int budget) => new(new() { Corfedo = new("Host=db") }, new() { MaxConnections = budget }, []);

    [Fact]
    public async Task Calls_beyond_the_active_limit_queue_in_order_and_a_full_queue_is_rejected()
    {
        var (host, invoker, gate) = Host();
        using var _ = host;
        var calls = Enumerable.Range(0, 9).Select(_ => invoker.InvokeAsync(new HeldRequest(), Invocation(), Ct).AsTask()).ToArray();
        await UntilAsync(() => gate.Entered == 1);
        var rejected = await Assert.ThrowsAsync<OperationFailure>(() => invoker.InvokeAsync(new HeldRequest(), Invocation(), Ct).AsTask());
        Assert.Equal(FailureCode.ResourceExhausted, rejected.Code);
        Assert.Equal(1, gate.Entered);
        gate.Release.SetResult();
        await Task.WhenAll(calls);
        Assert.Equal((9, 1), (gate.Entered, gate.MaximumRunning));
    }

    [Fact]
    public async Task Cancelled_and_expired_waiters_leave_the_queue()
    {
        var (host, invoker, gate) = Host();
        using var _ = host;
        var held = invoker.InvokeAsync(new HeldRequest(), Invocation(), Ct).AsTask();
        await UntilAsync(() => gate.Entered == 1);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var cancelled = invoker.InvokeAsync(new HeldRequest(), Invocation(), cancel.Token).AsTask();
        var expired = invoker.InvokeAsync(new HeldRequest(), Invocation(TimeSpan.FromMilliseconds(300)), Ct).AsTask();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(FailureCode.DeadlineExceeded, (await Assert.ThrowsAsync<OperationFailure>(() => expired)).Code);
        // Both slots are free again: the whole queue fits.
        var queued = Enumerable.Range(0, 8).Select(_ => invoker.InvokeAsync(new HeldRequest(), Invocation(), Ct).AsTask()).ToArray();
        await Task.Delay(50, Ct);
        Assert.DoesNotContain(queued, call => call.IsFaulted);
        gate.Release.SetResult();
        await Task.WhenAll([held, .. queued]);
        Assert.Equal(1 + 8, gate.Entered);
    }

    [Fact]
    public async Task Steps_read_admitted_and_system_operations_take_no_permit()
    {
        var (host, invoker, gate) = Host();
        using var _ = host;
        var held = invoker.InvokeAsync(new HeldRequest(), Invocation(), Ct).AsTask();
        await UntilAsync(() => gate.Entered == 1);
        Assert.NotNull(await invoker.InvokeAsync(new HeldReadRequest(), Invocation(), Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct));
        await invoker.InvokeSystemAsync(new SystemProbe(), cancellationToken: Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        gate.Release.SetResult();
        await held;
        // With one permit, a step that took its own permit would wait behind its parent.
        await invoker.InvokeAsync(new OrchestratedRequest { Step = true }, Invocation(), Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Contains("step", host.Services.GetRequiredService<AccessJournal>().Events);
    }
}
