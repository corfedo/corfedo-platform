using Corfedo.Testing.Hosting.EndToEnd;

namespace Corfedo.Channel.Mcp.Tests.EndToEnd;

[Trait("Category", "EndToEnd")]
public sealed class McpSearchTests
{
    [Fact(Explicit = true)]
    public async Task SDK_tools_read_real_builds_preserve_continuations_and_deny_deleted_pins()
    {
        await using var fleet = await EngineFleetFixture.CreateAsync(EngineTestInputs.Read(), TestOperations.Register);
        await using var reads = new McpSearchScenario(fleet.Forge, fleet.Request.RepositoryId);
        await fleet.RunAsync(new() { FirstPublication = reads.FirstPublicationAsync, Replacement = reads.ReplacementAsync, Deletion = reads.DeletionAsync });
    }
}
