using Corfedo.Testing.Hosting.EndToEnd;

namespace Corfedo.Features.Tests.Fleet.EndToEnd;

[Trait("Category", "EndToEnd")]
public sealed class EngineFleetTests
{
    [Fact(Explicit = true)]
    public async Task Real_search_nodes_publish_retain_rotate_repair_and_unload_exact_builds()
    {
        await using var fleet = await EngineFleetFixture.CreateAsync(EngineTestInputs.Read(), TestOperations.Register);
        await fleet.RunAsync();
    }
}
