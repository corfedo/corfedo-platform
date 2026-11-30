using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Features.Fleet.Composition;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.State;
using Corfedo.Features.Settings;
using Corfedo.Runtime.Changes;
using ChangeFeed = Corfedo.Runtime.Changes.Composition.ChangeFeed;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Security;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Runtime.Snapshots.Composition;
using Corfedo.Troupe;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Symbols;

namespace Corfedo.Features.Search.Composition;

/// <summary>
/// The Gateway's code search and reads: engine connections (<c>Search:EngineConnections</c>) over mutual TLS with the workload identity, read
/// limits (<c>Search:Reads</c>), the tally's admission lane (<c>Search:Tally</c>), routing state (<c>Search:Routing</c>) and the read
/// events (<c>Search:ReadEvents</c>) with their recorder. Routing, node and tenant state follow the change feed. The invocation lifetimes
/// must exceed the read deadline. The search history purge runs as a job (<see cref="SearchHistoryPurge"/>).
/// </summary>
public sealed class GatewaySearch : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<FleetSettings>().Requires<WorkloadIdentityFiles>().Requires<ChangeFeed>()
            .Requires<DurableWork>().Requires<OperationInvocation>();
        CertificateFiles.Add(component, CertificateFile.Presented, WorkloadSettingKeys.Certificate);
        component.Settings<EngineConnectionOptions>();
        component.Settings<ReadExecutionOptions>();
        component.Settings<TallyAdmissionOptions>();
        component.Settings<RoutingStoreOptions>();
        component.Settings<GatewayReadCompletedOptions>();
        SnapshotStores.Add<Guid, TenantAuthorization, TenantAuthorizationSource>(component);
        SnapshotStores.Add<Guid, TenantSettings, TenantSettingsSource>(component);
        component.Services(services => services.AddSingleton<IValidateOptions<InvocationLifetimeOptions>, ReadLifetimes>()
            .AddSingleton<EngineConnections>()
            .AddSingleton<GatewayReadCompletedPublisher>().AddSingleton<GatewayReadCompletedQueue>().AddScoped<GatewayReadEvents>()
            .AddHostedService<GatewayReadCompletedRecorder>()
            .AddScoped<GatewayContinuationTokens>()
            .AddSingleton<ReadContextFactory>()
            .AddSingleton<IDbContextFactory<CorfedoDbContext>>(p => p.GetRequiredService<ReadContextFactory>())
            .AddSingleton<RoutingStore>().AddSingleton<NodeStore>()
            .AddSingleton<IHostedService>(p => p.GetRequiredService<RoutingStore>())
            .AddSingleton<IHostedService>(p => p.GetRequiredService<NodeStore>())
            .AddSingleton<IChangeFeedSubscriber>(p => p.GetRequiredService<NodeStore>())
            .AddSingleton<IChangeFeedSubscriber>(p => p.GetRequiredService<RoutingStore>())
            .AddSingleton<IChangeFeedSubscriber, EngineWarmup>()
            .AddScoped<ReadAuthority>().AddScoped<CodeReads>()
            .AddSingleton(provider => new ReadAdmission(provider.GetRequiredService<ReadExecutionOptions>())).AddSingleton<TallyAdmission>()
            .AddSingleton<ReplicaSelector>()
            .AddSingleton<EngineSearchCall>().AddScoped<SearchGroupCall>().AddScoped<SearchExecutor>().AddScoped<SearchCompletion>()
                .AddScoped<SearchFlow>().AddScoped<SearchTally>()
            .AddScoped<SymbolLookup>().AddScoped<SymbolHydration>());
        component.Contribute<PlatformWork>(work => work.AddJob<PurgeActorSearchHistory, SearchHistoryPurgeExecutor>(SearchHistoryPurge.Definition));
    }
}

/// <summary>The unary invocation lifetime exceeds the longest read deadline (<c>Search:Reads:MaximumDeadline</c>).</summary>
internal sealed class ReadLifetimes(IOptions<ReadExecutionOptions> reads) : IValidateOptions<InvocationLifetimeOptions>
{
    public ValidateOptionsResult Validate(string? name, InvocationLifetimeOptions options)
    {
        try
        {
            options.Validate(reads.Value.MaximumDeadline);
        }
        catch (InvalidOperationException exception)
        {
            return ValidateOptionsResult.Fail(exception.Message);
        }
        return ValidateOptionsResult.Success;
    }
}
