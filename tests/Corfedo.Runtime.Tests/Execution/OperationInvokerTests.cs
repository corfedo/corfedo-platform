using System.Collections.Concurrent;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Microsoft.Extensions.DependencyInjection;
using MessagePack;
using Npgsql;

namespace Corfedo.Runtime.Tests.Execution;

[Operation("test.before", PlatformRole.Gateway)]
[Expose(PlatformRole.Api, PlatformRole.Mcp)]
[RequiresTenant(TenantPermissions.MembersRead)]
[MessagePackObject]
public sealed record BeforeRequest : IOperation<BeforeResponse>;
[MessagePackObject]
public sealed record BeforeResponse { [Key(0)] public long AccessRevision { get; init; } }
public sealed class BeforeHandler(OperationAccess access, AccessJournal journal) : IOperationHandler<BeforeRequest, BeforeResponse>
{
    public ValueTask<BeforeResponse> Handle(BeforeRequest operation, CancellationToken ct)
    {
        journal.Events.Enqueue("handle");
        return ValueTask.FromResult(new BeforeResponse { AccessRevision = access.Tenant.TenantAccessRevision });
    }
}

[Operation("test.locked", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.MembersWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record LockedRequest : IOperation<LockedResponse> { [Key(0)] public bool Check { get; init; } }
[MessagePackObject]
public sealed record LockedResponse;
public sealed class LockedHandler(IApplicationAccess access, AccessJournal journal) : IOperationHandler<LockedRequest, LockedResponse>
{
    public async ValueTask<LockedResponse> Handle(LockedRequest operation, CancellationToken ct)
    {
        journal.Events.Enqueue("lock");
        if (operation.Check) await access.RequireDeclaredAsync(ct);
        journal.Events.Enqueue("handle");
        return new();
    }
}

[Operation("test.unchecked", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[MessagePackObject]
public sealed record UncheckedRequest : IOperation<UncheckedResponse>;
[MessagePackObject]
public sealed record UncheckedResponse;
public sealed class UncheckedHandler(AccessJournal journal) : IOperationHandler<UncheckedRequest, UncheckedResponse>
{
    public ValueTask<UncheckedResponse> Handle(UncheckedRequest operation, CancellationToken ct)
    {
        journal.Events.Enqueue("handle");
        return ValueTask.FromResult(new UncheckedResponse());
    }
}

[Operation("test.orchestrated", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Steps)]
[MessagePackObject]
public sealed record OrchestratedRequest : IOperation<OrchestratedResponse> { [Key(0)] public bool Step { get; init; } }
[MessagePackObject]
public sealed record OrchestratedResponse;
public sealed class OrchestratedHandler(OperationSteps steps, AccessJournal journal) : IOperationHandler<OrchestratedRequest, OrchestratedResponse>
{
    public async ValueTask<OrchestratedResponse> Handle(OrchestratedRequest operation, CancellationToken ct)
    {
        if (operation.Step) await steps.InvokeAsync(new OrchestratedStep(), ct);
        journal.Events.Enqueue("handle");
        return new();
    }
}

[Operation("test.orchestrated_step", PlatformRole.Gateway)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Locked)]
public sealed record OrchestratedStep : IOperationStep<Unit>;
public sealed class OrchestratedStepHandler(IApplicationAccess access, AccessJournal journal) : IOperationHandler<OrchestratedStep, Unit>
{
    public async ValueTask<Unit> Handle(OrchestratedStep operation, CancellationToken ct)
    {
        await access.RequireDeclaredAsync(ct);
        journal.Events.Enqueue("step");
        return default;
    }
}

[Operation("test.system_probe", PlatformRole.Gateway)]
public sealed record SystemProbe : IInstallationOperation<Unit>;
public sealed class SystemProbeHandler(AccessJournal journal) : IOperationHandler<SystemProbe, Unit>
{
    public ValueTask<Unit> Handle(SystemProbe operation, CancellationToken ct) { journal.Events.Enqueue("system"); return default; }
}

// Records the scope a system invocation is bound to.
[Operation("test.tenant_system_probe", PlatformRole.Gateway)]
public sealed record TenantSystemProbe : ITenantSystemOperation<Unit> { public required Guid TenantId { get; init; } }
[Operation("test.installation_system_probe", PlatformRole.Gateway)]
public sealed record InstallationSystemProbe : IInstallationOperation<Unit>;
public sealed class SystemScopeProbeHandler(AccessJournal journal, InvocationContext invocation)
    : IOperationHandler<TenantSystemProbe, Unit>, IOperationHandler<InstallationSystemProbe, Unit>
{
    public ValueTask<Unit> Handle(TenantSystemProbe operation, CancellationToken ct) { journal.Events.Enqueue($"tenant {invocation.SystemTenantId}"); return default; }

    public ValueTask<Unit> Handle(InstallationSystemProbe operation, CancellationToken ct)
    {
        try { journal.Events.Enqueue($"tenant {invocation.SystemTenantId}"); }
        catch (InvalidOperationException) { journal.Events.Enqueue("unbound"); }
        return default;
    }
}

[Operation("test.unexposed", PlatformRole.Gateway)]
[RequiresActor]
public sealed record UnexposedProbe : IOperation<Unit>;
public sealed class UnexposedProbeHandler(AccessJournal journal) : IOperationHandler<UnexposedProbe, Unit>
{
    public ValueTask<Unit> Handle(UnexposedProbe operation, CancellationToken ct) { journal.Events.Enqueue("handle"); return default; }
}

[Operation("test.failing", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[MessagePackObject]
public sealed record FailingRequest : IOperation<FailingResponse>;
[MessagePackObject]
public sealed record FailingResponse;
public sealed class FailingHandler(AccessJournal journal) : IOperationHandler<FailingRequest, FailingResponse>
{
    public ValueTask<FailingResponse> Handle(FailingRequest operation, CancellationToken ct) => throw journal.Failure!;
}

public sealed record UncataloguedProbe : IOperation<Unit>;

public sealed class AccessJournal
{
    public ConcurrentQueue<string> Events { get; } = new();
    public bool Deny { get; set; }
    public Exception? Failure { get; set; }
}

// Tenant checks record in the operation access as production checks do, without a database.
public sealed class JournalAccess(OperationAccess operation, InvocationContext invocation, AccessJournal journal) : IApplicationAccess
{
    public Task<TenantAccessSnapshot> RequireTenantAsync(TenantPermissions required, CancellationToken ct)
    {
        journal.Events.Enqueue("check");
        if (journal.Deny) throw new OperationFailure(FailureCode.PermissionDenied, "Current product access is required.");
        var snapshot = new TenantAccessSnapshot { TenantId = invocation.Authority.TenantId, ActorId = invocation.Authority.ActorId,
            TenantAccessRevision = 7, ActorSecurityRevision = 1, Permissions = required, TenantName = "tenant" };
        operation.RecordTenant(required, snapshot);
        return Task.FromResult(snapshot);
    }

    public Task RequireDeclaredAsync(CancellationToken ct) => RequireTenantAsync(operation.Descriptor!.RequiredPermissions.Tenant, ct);
    public bool Delegates(RepositoryPermissions permissions) => throw new NotSupportedException();
    public bool DelegatesAllRepositories(RepositoryPermissions permissions) => throw new NotSupportedException();
    public IQueryable<RepositoryAccessSnapshot> Repositories(RepositoryPermissions required) => throw new NotSupportedException();
    public Task<bool> CoversAllRepositoriesAsync(RepositoryPermissions required, CancellationToken ct) => throw new NotSupportedException();
    public Task<RepositoryAccessSnapshot> RequireRepositoryAsync(long repositoryId, RepositoryPermissions required, CancellationToken ct) => throw new NotSupportedException();
    public Task RequireTenantRolePermissionsAsync(DelegatedPermissions permissions, CancellationToken ct) => throw new NotSupportedException();
    public Task RequireUserIdentityAsync(CancellationToken ct) => throw new NotSupportedException();
}

[Trait("Category", "Unit")]
public sealed class OperationInvokerTests
{
    private static readonly InvocationCaller Browser = new(PlatformRole.Web, AssertionKind.Direct, ChannelSet.Browser);

    [Fact]
    public async Task Before_placement_checks_entitlement_before_the_handler_and_exposes_the_snapshot()
    {
        await using var host = Host();
        var caller = new InvocationCaller(PlatformRole.Api, AssertionKind.Direct, ChannelSet.Api);
        Assert.Equal(7, (await host.Invoker.InvokeAsync(new BeforeRequest(), new(caller, Authority(InvocationChannel.Api)), Ct)).AccessRevision);
        Assert.Equal(["check", "handle"], host.Journal.Events);
        host.Journal.Events.Clear(); host.Journal.Deny = true;
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await host.Invoker.InvokeAsync(new BeforeRequest(), new(caller, Authority(InvocationChannel.Api)), Ct))).Code);
        Assert.Equal(["check"], host.Journal.Events);
    }

    [Fact]
    public async Task Locked_placement_leaves_the_check_to_the_handler_after_its_lock()
    {
        await using var host = Host();
        await host.Invoker.InvokeAsync(new LockedRequest { Check = true }, new(Browser, Authority(InvocationChannel.Browser)), Ct);
        Assert.Equal(["lock", "check", "handle"], host.Journal.Events);
        host.Journal.Events.Clear();
        var failure = await Assert.ThrowsAsync<OperationFailure>(async () =>
            await host.Invoker.InvokeAsync(new LockedRequest(), new(Browser, Authority(InvocationChannel.Browser)), Ct));
        Assert.Equal(FailureCode.Internal, failure.Code);
        Assert.Equal(["lock", "handle"], host.Journal.Events);
    }

    [Fact]
    public async Task Guard_rejects_an_operation_that_completes_without_its_declared_check()
    {
        await using var host = Host();
        var failure = await Assert.ThrowsAsync<OperationFailure>(async () =>
            await host.Invoker.InvokeAsync(new UncheckedRequest(), new(Browser, Authority(InvocationChannel.Browser)), Ct));
        Assert.Equal(FailureCode.Internal, failure.Code);
        Assert.Equal(["handle"], host.Journal.Events);
    }

    [Fact]
    public async Task Steps_placement_is_satisfied_only_by_checked_internal_steps()
    {
        await using var host = Host();
        await host.Invoker.InvokeAsync(new OrchestratedRequest { Step = true }, new(Browser, Authority(InvocationChannel.Browser)), Ct);
        Assert.Equal(["check", "step", "handle"], host.Journal.Events);
        host.Journal.Events.Clear();
        Assert.Equal(FailureCode.Internal, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await host.Invoker.InvokeAsync(new OrchestratedRequest(), new(Browser, Authority(InvocationChannel.Browser)), Ct))).Code);
        Assert.Equal(["handle"], host.Journal.Events);
        host.Journal.Events.Clear(); host.Journal.Deny = true;
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await host.Invoker.InvokeAsync(new OrchestratedRequest { Step = true }, new(Browser, Authority(InvocationChannel.Browser)), Ct))).Code);
        Assert.Equal(["check"], host.Journal.Events);
    }

    [Theory]
    [InlineData(InvocationChannel.Api, true)] [InlineData(InvocationChannel.Mcp, true)]
    [InlineData(InvocationChannel.Browser, false)] [InlineData(InvocationChannel.Ai, false)]
    public async Task A_caller_with_several_channels_asserts_each_of_them(InvocationChannel channel, bool admitted)
    {
        await using var host = Host();
        var caller = new InvocationCaller(PlatformRole.Api, AssertionKind.Direct, ChannelSet.Api | ChannelSet.Mcp);
        var invocation = new TrustedInvocation(caller, Authority(channel));
        if (admitted) await host.Invoker.InvokeAsync(new BeforeRequest(), invocation, Ct);
        else
        {
            var failure = await Assert.ThrowsAsync<OperationFailure>(async () => await host.Invoker.InvokeAsync(new BeforeRequest(), invocation, Ct));
            Assert.Equal(FailureCode.PermissionDenied, failure.Code);
            Assert.Equal("This workload cannot assert this actor invocation.", failure.Message);
            Assert.Empty(host.Journal.Events);
        }
    }

    [Theory]
    [InlineData(ChannelSet.Api, false)] [InlineData(ChannelSet.Api | ChannelSet.Browser, true)]
    public async Task A_direct_caller_asserts_only_its_origins(ChannelSet origins, bool admitted)
    {
        await using var host = Host();
        var caller = new InvocationCaller(PlatformRole.Api, AssertionKind.Direct, ChannelSet.Api) { Origins = origins };
        var authority = Authority(InvocationChannel.Api);
        var invocation = new TrustedInvocation(caller, authority with { Provenance = authority.Provenance with { Origin = InvocationChannel.Browser } });
        if (admitted) await host.Invoker.InvokeAsync(new BeforeRequest(), invocation, Ct);
        else
        {
            var failure = await Assert.ThrowsAsync<OperationFailure>(async () => await host.Invoker.InvokeAsync(new BeforeRequest(), invocation, Ct));
            Assert.Equal(FailureCode.PermissionDenied, failure.Code);
            Assert.Empty(host.Journal.Events);
        }
    }

    // The caller's workload decides reachability: no channel it states admits it to an operation exposed to other workloads.
    [Theory]
    [InlineData(InvocationChannel.Browser)] [InlineData(InvocationChannel.Api)] [InlineData(InvocationChannel.Mcp)]
    public async Task An_operation_is_admitted_only_for_the_workloads_it_is_exposed_to(InvocationChannel channel)
    {
        await using var host = Host();
        var caller = new InvocationCaller(PlatformRole.Web, AssertionKind.Direct, ChannelSet.Browser | ChannelSet.Api | ChannelSet.Mcp);
        var failure = await Assert.ThrowsAsync<OperationFailure>(async () =>
            await host.Invoker.InvokeAsync(new BeforeRequest(), new(caller, Authority(channel)), Ct));
        Assert.Equal(FailureCode.PermissionDenied, failure.Code);
        Assert.Equal("This workload cannot invoke this operation.", failure.Message);
        Assert.Empty(host.Journal.Events);
        await host.Invoker.InvokeAsync(new BeforeRequest(), new(caller with { Role = PlatformRole.Mcp }, Authority(channel)), Ct);
        Assert.Equal(["check", "handle"], host.Journal.Events);
    }

    [Fact]
    public async Task Callers_cannot_invoke_unknown_unexposed_step_or_system_operations()
    {
        await using var host = Host();
        var caller = new InvocationCaller(PlatformRole.Web, AssertionKind.Direct, ChannelSet.Browser | ChannelSet.Api | ChannelSet.Mcp | ChannelSet.Ai);
        var invocation = new TrustedInvocation(caller, Authority(InvocationChannel.Browser));
        foreach (var operation in new IOperation<Unit>[] { new UncataloguedProbe(), new UnexposedProbe(), new OrchestratedStep(), new SystemProbe() })
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () =>
                await host.Invoker.InvokeAsync(operation, invocation, Ct))).Code);
        Assert.Empty(host.Journal.Events);
        await host.Invoker.InvokeSystemAsync(new SystemProbe(), cancellationToken: Ct);
        Assert.Equal(["system"], host.Journal.Events);
    }

    [Fact]
    public async Task A_tenant_system_operation_is_bound_to_its_tenant_and_an_installation_operation_runs_unbound()
    {
        await using var host = Host();
        var tenant = Guid.NewGuid();
        await host.Invoker.InvokeSystemAsync(new TenantSystemProbe { TenantId = tenant }, Ct);
        await host.Invoker.InvokeSystemAsync(new InstallationSystemProbe(), Ct);
        Assert.Equal([$"tenant {tenant}", "unbound"], host.Journal.Events);
        await Assert.ThrowsAsync<ArgumentException>(async () => await host.Invoker.InvokeSystemAsync(new TenantSystemProbe { TenantId = Guid.Empty }, Ct));
        Assert.Equal(2, host.Journal.Events.Count);
    }

    public static TheoryData<Exception, FailureCode, string> DatabaseFailures => new()
    {
        { Postgres(PostgresErrorCodes.TooManyConnections), FailureCode.Unavailable, "The database has no free connections." },
        { new NpgsqlException("The connection pool has been exhausted, either raise 'Max Pool Size' (currently 26) or 'Timeout' (currently 15 seconds) in your connection string.",
            new TimeoutException()), FailureCode.Unavailable, "The database has no free connections." },
        { new InvalidOperationException("A transient failure.", Postgres(PostgresErrorCodes.TooManyConnections)), FailureCode.Unavailable,
            "The database has no free connections." },
        { new NpgsqlException("The operation has timed out", new TimeoutException()), FailureCode.Unavailable, "The authoritative database is unavailable." },
        { Postgres(PostgresErrorCodes.CannotConnectNow), FailureCode.Unavailable, "The authoritative database is unavailable." },
        { Postgres(PostgresErrorCodes.QueryCanceled), FailureCode.DeadlineExceeded, "A database statement exceeded its time limit." },
        { Postgres(PostgresErrorCodes.UniqueViolation), FailureCode.Internal, "The destination failed." }
    };

    [Theory]
    [MemberData(nameof(DatabaseFailures))]
    public async Task Database_failures_map_to_their_failure_and_text(Exception error, FailureCode code, string message)
    {
        var failure = await InvokeFailingAsync(error);
        Assert.Equal(code, failure.Code);
        Assert.Equal(message, failure.Message);
    }

    internal static async Task<OperationFailure> InvokeFailingAsync(Exception error)
    {
        await using var host = Host();
        host.Journal.Failure = error;
        return await Assert.ThrowsAsync<OperationFailure>(async () =>
            await host.Invoker.InvokeAsync(new FailingRequest(), new(Browser, Authority(InvocationChannel.Browser)), Ct));
    }

    private static PostgresException Postgres(string sqlState) => new("failure", "ERROR", "ERROR", sqlState);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static InvocationAuthority Authority(InvocationChannel channel) => new()
    {
        Selection = ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = DelegatedPermissions.ActiveAll,
        ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(),
        Provenance = channel == InvocationChannel.Ai
            ? new() { CorrelationId = Guid.NewGuid(), Channel = channel, Origin = InvocationChannel.Browser, RunId = Guid.NewGuid(), ToolInvocationId = Guid.NewGuid() }
            : new() { CorrelationId = Guid.NewGuid(), Channel = channel, Origin = channel }
    };

    private static InvokerHost Host() => new(InvokerServices.Build(new([PlatformRole.Gateway])));

    private sealed class InvokerHost(Microsoft.Extensions.Hosting.IHost host) : IAsyncDisposable
    {
        public OperationInvoker Invoker => host.Services.GetRequiredService<OperationInvoker>();
        public AccessJournal Journal => host.Services.GetRequiredService<AccessJournal>();
        public ValueTask DisposeAsync() { host.Dispose(); return ValueTask.CompletedTask; }
    }
}
