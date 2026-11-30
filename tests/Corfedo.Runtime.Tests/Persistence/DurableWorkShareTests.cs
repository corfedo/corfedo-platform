using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Runtime.Tests.Persistence;

[Trait("Category", "Unit")]
public sealed class DurableWorkShareTests
{
    // Running work's renewals and ends share the fixed run connections instead of one per dispatch pool slot.
    [Fact]
    public void A_process_with_a_Work_host_reserves_its_loops_connections_plus_the_run_connections_and_one_listener()
    {
        var services = new ServiceCollection().AddSingleton(new WorkConnections(Listener: 1, Passes: 9, Housekeeping: 3, Runs: 40));
        DurableWork.AddStore(services);

        Assert.Equal([(DatabasePools.WorkName, 9 + 3 + DurableWork.RunConnections), (DatabasePools.WorkListenerName, 1)], Shares(services));
    }

    [Fact]
    public void A_process_without_a_Work_host_reserves_the_run_connections_and_one_listener()
    {
        var services = new ServiceCollection();
        DurableWork.AddStore(services);

        Assert.Equal([(DatabasePools.WorkName, DurableWork.RunConnections), (DatabasePools.WorkListenerName, 1)], Shares(services));
    }

    private static (string, int)[] Shares(IServiceCollection services)
    {
        using var provider = services.BuildServiceProvider();
        return provider.GetServices<DatabaseShare>().Select(x => (x.Name, x.Connections)).ToArray();
    }
}
