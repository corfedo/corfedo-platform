using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Execution.Providers;
using Corfedo.Ai.Execution.Recovery;
using Corfedo.Ai.Execution.Tools;
using Corfedo.Ai.Providers.Composition;
using Corfedo.Ai.Runs.Composition;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Ai.Execution.Composition;

/// <summary>
/// The AI executor (<c>Ai:Execution</c>): the agent loop with its tools and provider model clients, and the recovery of overdue runs and waits;
/// <see cref="AiInstanceDispatch"/> runs due instances. Tools call Gateway through the host's gateway of the AI Executor workload.
/// </summary>
public sealed class AiExecutorOwner : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<AiProviders>().Requires<AiRunSettings>().Requires<ProductSecrets>().Requires<OperationInvocation>()
            .Requires<AiInstanceLeases>();
        component.Settings<AgentExecutionOptions>();
        // The loop, its tools and the provider model clients over the provider HTTP handler.
        component.Services(services => services.AddSingleton<IAgentModelClients, ProviderModelClients>()
            .AddSingleton<AgentFiles>().AddSingleton<AgentTools>().AddSingleton<AgentLoop>());
        // The recovery of overdue runs and expired waits, once per interval across the executors.
        component.Contribute<PlatformWork>(work =>
            work.AddPeriodicJob<RecoverAgentDeadlines, AgentRecoveryExecutor>(AgentRecoverySweep.Definition, AgentRecoverySweep.Interval));
    }
}
