using Corfedo.Testing.Hosting.EndToEnd;

namespace Corfedo.Features.Tests.Search.EndToEnd;

[Trait("Category", "EndToEnd")]
public sealed class ModuleRankingSearchTests
{
    [Fact(Explicit = true)]
    public async Task Paged_search_over_two_nodes_returns_every_file_once_in_the_order_of_one_node()
    {
        await using var fleet = await EngineFleetFixture.CreateAsync(EngineTestInputs.Read(), TestOperations.Register, ModuleRankingScenario.Repositories);
        await ModuleRankingScenario.RunAsync(fleet);
    }
}
