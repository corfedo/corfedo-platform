using Corfedo.Ai.Execution;
using Corfedo.Ai.Execution.Claims;
using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Providers.Connectivity;
using Corfedo.Ai.Journal;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Corfedo.Ai.Execution.Composition;
using Corfedo.Ai.Execution.Recovery;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Host.Process;
using Corfedo.Host.Roles;
using Corfedo.Host.Transport;
using Corfedo.Troupe;
using Corfedo.Troupe.Testing;
using Corfedo.Work;
using Corfedo.Work.Testing;

namespace Corfedo.Ai.Tests.Fixtures;

/// <summary>
/// The <c>combined</c> profile's Gateway, AI API, script and AI Executor roles in one process, or the <c>ai-executor</c> profile alone, composed
/// over real PostgreSQL and Corfedo Work with a scripted model provider and short leases. The combined profile's other roles take no part in
/// AI runs; its full composition is checked by the Host tests.
/// </summary>
internal static class ExecutionTestHost
{
    public static AgentExecutionOptions Fast { get; } = new()
    {
        Lease = TimeSpan.FromSeconds(3), TransactionTimeout = TimeSpan.FromMilliseconds(900), DeltaFlush = TimeSpan.FromMilliseconds(50)
    };

    /// <summary>Readers poll every 100 ms and send a heartbeat every second.</summary>
    public static RunJournalOptions FastJournal { get; } = new() { Poll = TimeSpan.FromMilliseconds(100), Heartbeat = TimeSpan.FromSeconds(1) };

    // The Gateway, AI API, script and AI Executor roles of the combined profile.
    private static void CombinedConsumed(IRoleBuilder root)
    {
        new GatewayRole().Compose(root);
        new AiApiRole().Compose(root);
        new AiScriptsRole().Compose(root);
        new AiExecutorRole().Compose(root);
    }

    // The Gateway, AI API and script roles of the combined profile with its AI Executor without the dispatch of due instances.
    private static void CombinedUnconsumed(IRoleBuilder root)
    {
        new GatewayRole().Compose(root);
        new AiApiRole().Compose(root);
        new AiScriptsRole().Compose(root);
        ExecutorUnconsumed(root);
    }

    // The AI Executor role's components except the dispatch of due instances (AiExecutorRole without AiInstanceDispatch); a role requires
    // components, so the role itself cannot be composed without one of them.
    private static void ExecutorUnconsumed(IRoleBuilder root) =>
        root.Requires<PlatformProcess>().Requires<AiExecutorHost>().Requires<AiExecutorOwner>().Requires<AiExecutorCalls>();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A started host; without <paramref name="consume"/> it is a slice within the profile without the dispatch of due instances, so tests
    /// claim instances by key and drive the executor operations. <paramref name="models"/> replaces the provider model clients, or <paramref name="http"/> the provider HTTP handler they use.
    /// <paramref name="configuration"/> adds settings values. With <paramref name="executorOnly"/> the process hosts AI Executor alone.
    /// <paramref name="gateway"/> replaces the Gateway client of AI Executor's tool calls and <paramref name="scripts"/> that of the scripts' calls.
    /// Without <paramref name="deadlineRecovery"/> the deadline recovery job is paused (<see cref="PauseDeadlineRecoveryAsync"/>).
    /// <paramref name="overrides"/> replaces further services.
    /// </summary>
    public static async Task<IHost> StartAsync(IdentityFixture fixture, IAgentModelClients? models, bool consume = true, IInterceptor? interceptor = null,
        AgentExecutionOptions? options = null, ProviderHttp? http = null, IReadOnlyDictionary<string, string?>? configuration = null,
        RunJournalOptions? journal = null, bool executorOnly = false, IGateway? gateway = null, IGateway? scripts = null, bool deadlineRecovery = true,
        Action<IHostApplicationBuilder>? overrides = null)
    {
        var host = await StartAsync(await fixture.Database.CreateRuntimeConnectionAsync(), await fixture.Database.CreateAuthenticationConnectionAsync(), models,
            consume, interceptor, options, http, configuration, journal, executorOnly, gateway, scripts, overrides);
        if (!deadlineRecovery) await PauseDeadlineRecoveryAsync(host, fixture);
        return host;
    }

    /// <summary>
    /// Pauses the deadline recovery job (<see cref="AgentRecoverySweep"/>) through <paramref name="host"/>, so runs and waits past their deadline
    /// stay open until the test expires them. The pause is stored, so later hosts over the database keep it; an occurrence claimed before the
    /// pause ends first.
    /// </summary>
    public static async Task PauseDeadlineRecoveryAsync(IHost host, IdentityFixture fixture)
    {
        await using (var db = fixture.SystemDb())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            await host.Services.GetRequiredService<JobOperations>().PauseAsync(db.Database.WorkTransaction(), AgentRecoverySweep.Definition, Ct);
            await transaction.CommitAsync(Ct);
        }
        await Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.SystemDb();
            return !await db.Database.SqlQueryRaw<bool>("SELECT EXISTS (SELECT 1 FROM " + DurableWork.Schema
                + ".jobs WHERE definition = {0} AND state = 0 AND lease_expires_at IS NOT NULL) AS \"Value\"", AgentRecoverySweep.Definition.Key).SingleAsync(Ct);
        }, "the running deadline recovery to end", TimeSpan.FromSeconds(30));
    }

    public static async Task<IHost> StartAsync(string connection, string authentication, IAgentModelClients? models, bool consume = true,
        IInterceptor? interceptor = null, AgentExecutionOptions? options = null, ProviderHttp? http = null,
        IReadOnlyDictionary<string, string?>? configuration = null, RunJournalOptions? journal = null, bool executorOnly = false, IGateway? gateway = null,
        IGateway? scripts = null, Action<IHostApplicationBuilder>? overrides = null)
    {
        var values = ProfileHost.Values(options ?? Fast);
        // The run journal belongs to AI API, which an executor-only process does not host.
        if (!executorOnly) foreach (var (key, value) in ProfileHost.Values(journal ?? FastJournal)) values[key] = value;
        foreach (var (key, value) in configuration ?? new Dictionary<string, string?>()) values[key] = value;
        var host = AccessTestHost.Build(connection, authentication, TestOperations.Gateway, interceptor,
            executorOnly ? AccessTestHost.AiExecutor : AccessTestHost.Combined, values, builder =>
            {
                if (models is not null) builder.ReplaceForTest<IAgentModelClients>(ProfileHost.Owner, ServiceDescriptor.Singleton(models));
                if (http is not null) builder.ReplaceForTest<ProviderHttp>(ProfileHost.Owner, ServiceDescriptor.Singleton(http));
                if (gateway is not null) builder.ReplaceGateway(PlatformRole.AiExecutor, gateway);
                if (scripts is not null) builder.ReplaceGateway(PlatformRole.AiScripts, scripts);
                overrides?.Invoke(builder);
            }, slice: executorOnly ? consume ? null : ExecutorUnconsumed : consume ? CombinedConsumed : CombinedUnconsumed);
        try { await host.StartAsync(Ct); }
        catch { await host.DisposeAsync(); throw; }
        return host;
    }

    public static async Task<StartAgentRunResponse> StartRunAsync(IHost host, IdentityFixture fixture, Guid profile, AiRunLimits? limits = null,
        IReadOnlyList<AiClientTool>? clientTools = null, string text = "Where is the index built?", Guid? conversation = null, string? outputSchema = null,
        AiSourceRestriction? sources = null) =>
        await Invoke(host, new StartAgentRunRequest
        {
            ConversationId = conversation, ClientMessageId = Guid.NewGuid(), Text = text, ProfileId = profile, Limits = limits, ClientTools = clientTools ?? [],
            OutputSchema = outputSchema, Sources = sources ?? AiSourceRestriction.All
        }, fixture.Authority);

    /// <summary>A client tool that takes a required string <c>path</c>.</summary>
    public static AiClientTool OpenEditor { get; } = new()
    {
        Name = "open_editor", Description = "Opens a file in the caller's editor.",
        ParametersSchema = """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}"""
    };

    public static async Task UntilAsync(IdentityFixture fixture, Func<CorfedoDbContext, Task<bool>> condition, string description, TimeSpan? timeout = null) =>
        await Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.TenantDb();
            return await condition(db);
        }, description, timeout ?? TimeSpan.FromSeconds(30));

    public static async Task<TResponse> Invoke<TResponse>(IHost host, IOperation<TResponse> request, InvocationAuthority authority) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(request, new TrustedInvocation(AccessTransport.TestSender(), authority), Ct);

    public static IAsyncEnumerable<WatchAgentRunItem> Watch(IHost host, WatchAgentRunRequest request, InvocationAuthority authority,
        CancellationToken cancellationToken) =>
        host.Services.GetRequiredService<OperationInvoker>().StreamAsync(request, new TrustedInvocation(AccessTransport.TestSender(), authority), cancellationToken);

    public static async Task<T> System<T>(IHost host, ISystemOperation<T> operation) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeSystemAsync(operation, Ct);

    public static async Task UntilEndedAsync(IdentityFixture fixture, Guid run, TimeSpan? timeout = null) =>
        await Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.TenantDb();
            return await db.AgentRuns.AnyAsync(x => x.Id == run && x.Outcome != null, Ct);
        }, "run outcome", timeout ?? TimeSpan.FromSeconds(30));

    /// <summary>The instance's Corfedo Work lease fields; its times are the database's, read at <see cref="LeaseRecord.ReadAt"/>.</summary>
    public static async Task<LeaseRecord> LeaseAsync(IHost host, Guid instance) =>
        await host.Services.GetRequiredService<LeaseOperations>().ReadAsync(Source(host), instance, Ct)
        ?? throw new InvalidOperationException($"Agent instance {instance} has no record.");

    /// <summary>Moves every time of the instance's record back by <paramref name="by"/>, as if it had passed for the record; a negative span postpones it.</summary>
    public static async Task AgeAsync(IHost host, Guid instance, TimeSpan by) =>
        Assert.True(await new RecordAgeing(host.Services.GetRequiredService<IWorkStore>()).AgeAsync(Source(host), instance, by, Ct));

    /// <summary>
    /// Ages the instance's lease as if its executor stopped renewing it an hour ago, long enough for any takeover backoff; an instance whose lease
    /// is not held stays as it is.
    /// </summary>
    public static async Task ExpireLeaseAsync(IHost host, Guid instance)
    {
        var lease = await LeaseAsync(host, instance);
        if (lease.ExpiresAt is { } expires) await AgeAsync(host, instance, expires - lease.ReadAt + TimeSpan.FromHours(1));
    }

    /// <summary>Instances that are due: dispatched to run now or after a recovery backoff.</summary>
    public static async Task<int> DueAsync(IHost host, CorfedoDbContext db)
    {
        var instances = await db.AgentInstances.Select(x => x.AgentInstanceId).ToListAsync(Ct);
        return (await host.Services.GetRequiredService<LeaseOperations>().ReadManyAsync(Source(host), instances, Ct)).Values.Count(x => x.DueAt is not null);
    }

    /// <summary>Instances whose lease is held.</summary>
    public static async Task<int> LeasedAsync(IHost host, CorfedoDbContext db)
    {
        var instances = await db.AgentInstances.Select(x => x.AgentInstanceId).ToListAsync(Ct);
        return (await host.Services.GetRequiredService<LeaseOperations>().ReadManyAsync(Source(host), instances, Ct)).Values.Count(x => x.ExpiresAt is not null);
    }

    /// <summary>Whether the instance is due now, rather than after a recovery backoff.</summary>
    public static async Task<bool> DueNowAsync(IHost host, Guid instance)
    {
        var lease = await LeaseAsync(host, instance);
        return lease.DueAt <= lease.ReadAt;
    }

    /// <summary>The instance's lease epoch: how often it was claimed.</summary>
    public static async Task<long> EpochAsync(IHost host, Guid instance) => (await LeaseAsync(host, instance)).Epoch;

    /// <summary>
    /// Claims a due instance by key as the given executor, or this process, and runs its first guarded transaction; null when it is not
    /// claimable or not to run.
    /// </summary>
    public static async Task<AgentClaim?> ClaimAsync(IHost host, IdentityFixture fixture, Guid instance, Guid? executor = null)
    {
        var claimed = await host.Services.GetRequiredService<LeaseOperations>().ClaimAsync(Source(host), instance, Ct,
            executor is { } owner ? new OwnerId(owner) : null);
        return claimed is null ? null : await System(host, new ClaimAgentInstance { TenantId = fixture.Tenant, Lease = claimed.Lease });
    }

    /// <summary>
    /// Marks the instance running under a lease of a new owner without a new attempt, and returns its fence under the instance's latest attempt:
    /// in one transaction it makes the instance due, claims it by key as an executor would and marks it running, so a dispatching host cannot
    /// claim it first.
    /// </summary>
    public static async Task<AgentFence> HoldAsync(IHost host, IdentityFixture fixture, Guid run, Guid instance)
    {
        var lease = await ClaimForTestAsync(host, fixture, instance, db => db.AgentInstances.Where(x => x.AgentInstanceId == instance)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.State, AgentInstanceState.Running), Ct));
        await using var db = fixture.TenantDb();
        var attempt = await db.AgentInstanceAttempts.Where(x => x.AgentInstanceId == instance).MaxAsync(x => (int?)x.AttemptNumber, Ct) ?? 0;
        return new() { TenantId = fixture.Tenant, RunId = run, Lease = lease, AttemptNumber = attempt };
    }

    /// <summary>
    /// Claims the instance by key for a new owner without running it: in one transaction it makes the instance due, claims it and applies
    /// <paramref name="change"/>, so a dispatching host cannot claim it first. The lease lasts the host's lease duration.
    /// </summary>
    public static async Task<Lease<Guid>> ClaimForTestAsync(IHost host, IdentityFixture fixture, Guid instance, Func<CorfedoDbContext, Task>? change = null)
    {
        var leases = host.Services.GetRequiredService<LeaseOperations>();
        await using var db = fixture.TenantDb();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        Assert.True(await leases.ScheduleAsync(db.Database.WorkTransaction(), Source(host), instance, Due.Now, cancellationToken: Ct));
        var claim = Assert.Single(await leases.ClaimAsync(db.Database.WorkTransaction(), Source(host), [instance], 1, Ct, OwnerId.New()));
        if (change is not null) await change(db);
        await transaction.CommitAsync(Ct);
        return claim.Lease;
    }

    /// <summary>
    /// The executor's lease source: the one the dispatch registered, or in a host without dispatch the same definition, which claims by key
    /// need no registration for. A host without AI Executor reads through the definition the model maps.
    /// </summary>
    public static LeaseSource<Guid> Source(IHost host) =>
        host.Services.GetService<AgentInstanceSource>()?.Source
        ?? (host.Services.GetService<AgentExecutionOptions>() is { } options ? new AgentInstanceSource(options).Source : AgentInstanceLeases.Source);

    public static async Task<Guid> RootAsync(IdentityFixture fixture)
    {
        await using var db = fixture.TenantDb();
        return await db.AgentInstances.Where(x => x.ParentInvocationId == null).Select(x => x.AgentInstanceId).SingleAsync(Ct);
    }
}
