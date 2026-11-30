using Corfedo.Ai.Conversations;
using Corfedo.Ai.Journal;
using Corfedo.Ai.Providers.Composition;
using Corfedo.Ai.Traces;
using Corfedo.Ai.Traces.Composition;
using Corfedo.Contracts.Integrations;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Ai.Runs.Composition;

/// <summary>
/// The AI API's collaborators: run starts with their sources and context references, run provenance, trace access under the installation's
/// agent trace ceiling, the run journal (<c>Ai:Journal</c>), whose readers wake on Corfedo Work signals, with its text retention sweep, the purge of deleted
/// conversations, which publish their deletion, and the subscription to installation revocations (<see cref="AiSubscriptions"/>), which revokes
/// the credential of runs started through a revoked installation. Run
/// starts, wait resolutions and cancellations make agent instances due and stop them through <see cref="AiInstanceLeases"/>.
/// </summary>
public sealed class AiApiOwner : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<AiProviders>().Requires<AiRunSettings>().Requires<AiTraceSettings>().Requires<ProductSecrets>()
            .Requires<OperationInvocation>().Requires<DurableEvents>().Requires<AiInstanceLeases>();
        component.Settings<RunJournalOptions>();
        component.Services(services => services.AddScoped<AgentTraceAccess>().AddSingleton<RunEventSignals>()
            .AddScoped<RunProvenance>().AddScoped<RunSources>().AddScoped<RunContextReferences>().AddScoped<RunStarts>());
        // The retention job purges ended runs' text deltas and the conversation purge removes deleted conversations, each once per interval
        // across the AI API's replicas.
        component.Contribute<PlatformWork>(work => work
            .AddPeriodicJob<PurgeRunTexts, RunTextRetentionExecutor>(RunTextRetention.Definition, RunTextRetention.Interval)
            .AddPeriodicJob<PurgeDeletedConversations, ConversationPurgeExecutor>(ConversationPurgeSweep.Definition, ConversationPurgeSweep.Interval)
            .AddSubscription<IntegrationInstallationRevoked, AiEventHandler>(AiSubscriptions.InstallationRevoked));
    }
}
