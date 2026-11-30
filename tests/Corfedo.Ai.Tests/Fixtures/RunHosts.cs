using Corfedo.Ai.Execution;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Journal;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Testing.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Ai.Tests.Fixtures;

/// <summary>
/// AI API and AI Executor over one database, either combined in each process or split: AI API with Gateway behind a gRPC transport, reached
/// remotely as a Web process reaches it, and executor processes of their own whose composed Gateway client sends tool calls to that Gateway's
/// internal listener with the AI Executor workload certificate of its profile files.
/// </summary>
internal sealed class RunHosts : IAsyncDisposable
{
    private readonly IdentityFixture _fixture;
    private readonly RunJournalOptions _journal;
    private readonly Action<IHostApplicationBuilder>? _overrides;
    private readonly List<IHost> _executors = [];
    private AccessTransport? _api;

    private RunHosts(IdentityFixture fixture, bool split, RunJournalOptions journal, Action<IHostApplicationBuilder>? overrides) =>
        (_fixture, Split, _journal, _overrides) = (fixture, split, journal, overrides);

    public bool Split { get; }

    /// <summary>The AI API the caller reaches: the split AI API over gRPC, or the latest combined process in process.</summary>
    public IGateway Api => _api?.Remote ?? new LocalGateway(Invoker(_executors[^1]), AccessTransport.TestSender());

    /// <summary>The AI API process's invoker, for its system operations.</summary>
    public OperationInvoker ApiInvoker => _api?.Destination ?? Invoker(_executors[^1]);

    /// <summary>The latest executor process; combined, it also serves AI API.</summary>
    public IHost Executor => _executors[^1];

    /// <summary>
    /// Starts the AI API and an executor process with <paramref name="models"/>; split, without models no executor starts. Without
    /// <paramref name="consume"/> the executor process executes nothing on its own. <paramref name="overrides"/> replaces services of
    /// every process.
    /// </summary>
    public static async Task<RunHosts> StartAsync(IdentityFixture fixture, bool split, IAgentModelClients? models, AgentExecutionOptions? options = null,
        RunJournalOptions? journal = null, bool consume = true, Action<IHostApplicationBuilder>? overrides = null)
    {
        var hosts = new RunHosts(fixture, split, journal ?? ExecutionTestHost.FastJournal, overrides);
        try
        {
            if (split) hosts._api = await hosts.StartApiAsync();
            if (models is not null || !split) await hosts.StartExecutorAsync(models, options, consume);
            return hosts;
        }
        catch { await hosts.DisposeAsync(); throw; }
    }

    /// <summary>Starts another executor process, combined with AI API unless split; split, it reaches the AI API process current at its start.</summary>
    public async Task<IHost> StartExecutorAsync(IAgentModelClients? models, AgentExecutionOptions? options = null, bool consume = true)
    {
        var host = Split
            ? await ExecutionTestHost.StartAsync(_fixture, models, consume, options: options, executorOnly: true, overrides: _overrides,
                configuration: new Dictionary<string, string?>(_api!.Files.CallerIdentity(PlatformRole.AiExecutor))
                    { ["Workload:Addresses:gateway"] = _api.Address.ToString() })
            : await ExecutionTestHost.StartAsync(_fixture, models, consume, options: options, journal: _journal, overrides: _overrides);
        _executors.Add(host);
        return host;
    }

    public async Task<StartAgentRunResponse> StartRunAsync(Guid profile, IReadOnlyList<AiClientTool>? clientTools = null) =>
        await Api.InvokeAsync(new StartAgentRunRequest
        {
            ClientMessageId = Guid.NewGuid(), Text = "Where is the index built?", ProfileId = profile, ClientTools = clientTools ?? []
        }, _fixture.Authority, TestContext.Current.CancellationToken);

    public IAsyncEnumerable<WatchAgentRunItem> Watch(WatchAgentRunRequest request, CancellationToken cancellationToken) =>
        Api.StreamAsync(request, _fixture.Authority, cancellationToken);

    public async Task<T> Invoke<T>(IOperation<T> operation) => await Api.InvokeAsync(operation, _fixture.Authority, TestContext.Current.CancellationToken);

    /// <summary>Runs an AI API system operation in the AI API process.</summary>
    public async Task<T> System<T>(ISystemOperation<T> operation) =>
        await ApiInvoker.InvokeSystemAsync(operation, TestContext.Current.CancellationToken);

    /// <summary>Stops an executor process gracefully; its running instances are released.</summary>
    public async Task StopAsync(IHost executor)
    {
        _executors.Remove(executor);
        await executor.StopAsync(TestContext.Current.CancellationToken);
        executor.Dispose();
    }

    /// <summary>Replaces the split AI API process with a new one; callers and executors started afterwards reach the new process.</summary>
    public async Task RestartApiAsync()
    {
        var replaced = _api!;
        _api = await StartApiAsync();
        await replaced.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var executor in _executors) executor.Dispose();
        if (_api is not null) await _api.DisposeAsync();
    }

    private async Task<AccessTransport> StartApiAsync()
    {
        var connection = await _fixture.Database.CreateRuntimeConnectionAsync();
        return await AccessTransport.StartAsync(_fixture, TestOperations.Gateway, connectionOverride: connection, profile: AccessTestHost.GatewayAndAiApi,
            configuration: ProfileHost.Values(_journal), overrides: _overrides);
    }

    private static OperationInvoker Invoker(IHost host) => host.Services.GetRequiredService<OperationInvoker>();
}
