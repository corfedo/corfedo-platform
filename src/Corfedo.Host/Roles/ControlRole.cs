using Corfedo.Features.Fleet.Composition;
using Corfedo.Features.Indexing.Composition;
using Corfedo.Host.Process;
using Corfedo.Host.Transport;
using Corfedo.Troupe;

namespace Corfedo.Host.Roles;

/// <summary>The Control owner, its indexing and fleet components with their consumers and loops, and the engine listener.</summary>
public sealed class ControlRole : IRole
{
    public static string Name => "control";
    public void Compose(IRoleBuilder role) =>
        role.Requires<PlatformProcess>().Requires<ControlHost>().Requires<ControlIndexing>().Requires<ControlIndexingConsumer>().Requires<IndexingRecovery>()
            .Requires<ControlFleet>().Requires<ControlFleetConsumer>().Requires<FleetHealth>().Requires<EngineListener>();
}
