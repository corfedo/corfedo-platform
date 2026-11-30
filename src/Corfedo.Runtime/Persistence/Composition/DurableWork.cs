using Corfedo.Runtime.Scheduling;
using Corfedo.Troupe;
using Corfedo.Work;
using Corfedo.Work.PostgreSql;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Runtime.Persistence.Composition;

/// <summary>
/// Corfedo Work over the product database with the runtime credential: the PostgreSQL store in the framework schema <see cref="Schema"/>, its
/// signals and the host. A process only verifies the schema, which <c>migrate</c> applies and grants to the runtime roles, and refuses to start
/// when it is missing, older than this release or not granted to its login. Dispatch starts once the host has started (<see cref="WorkDispatch"/>).
/// Areas require this component and register their lease sources, jobs and host settings through <see cref="PlatformWork"/>.
/// </summary>
public sealed class DurableWork : IComponent
{
    public const string Schema = "work";

    /// <summary>
    /// The Work pool's connections beyond its background loops: the statements of running work (renewals, releases and ends), each a
    /// single round trip, and in a process without a Work host, its requests and signals. <see cref="WorkConnections.Runs"/>, the sum of the
    /// dispatch pools' capacities, only bounds those statements from above, and counted in full it exceeds the roles' connection budgets.
    /// </summary>
    public const int RunConnections = 4;

    private const string ListenerKey = "work-listener";

    /// <summary>
    /// How long holders have on shutdown to end or give back their records before Corfedo Work releases them, which covers a holder's last
    /// guarded transactions. The host's shutdown timeout and the deployment's stop grace period are longer.
    /// </summary>
    public static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(20);

    public void Compose(IComponentBuilder component)
    {
        component.Requires<DatabaseConnectionSettings>();
        component.Contribute<PlatformWork>(work =>
        {
            AddStore(work.Services);
            work.Services.AddHostedService<WorkDispatch>();
            work.Configure(builder => builder.ShutdownGrace(ShutdownGrace).StartMode(StartMode.Manual));
        });
    }

    /// <summary>
    /// The store over the process's Work pool, keyed by the schema, without the host: a process that requests work it does not run, such as
    /// the operator command process, registers only this. The Work pool's share is the background loops' connections that the host computes
    /// from its registrations (<see cref="WorkConnections"/>) plus <see cref="RunConnections"/>; the signal listener has a pool of its own.
    /// </summary>
    public static void AddStore(IServiceCollection services)
    {
        services.AddSingleton(provider => new DatabaseShare(DatabasePools.WorkName,
                (provider.GetService<WorkConnections>() is { } work ? work.Passes + work.Housekeeping : 0) + RunConnections))
            .AddSingleton(new DatabaseShare(DatabasePools.WorkListenerName, 1))
            .AddKeyedSingleton(Schema, (provider, _) => provider.GetRequiredService<DatabasePools>().Work)
            .AddKeyedSingleton(ListenerKey, (provider, _) => provider.GetRequiredService<DatabasePools>().WorkListener);
        services.AddPostgreSqlWorkStore(Schema, WorkSchemaMode.Verify, dataSourceKey: Schema, listenerDataSourceKey: ListenerKey);
    }
}
