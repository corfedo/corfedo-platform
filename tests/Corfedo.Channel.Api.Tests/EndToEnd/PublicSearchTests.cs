using Corfedo.Testing.Hosting.EndToEnd;

namespace Corfedo.Channel.Api.Tests.EndToEnd;

[Trait("Category", "EndToEnd")]
public sealed class PublicSearchTests
{
    [Fact(Explicit = true)]
    public async Task Real_HTTP_reads_preserve_connection_authority_continuations_and_retained_bytes()
    {
        await using var fleet = await EngineFleetFixture.CreateAsync(EngineTestInputs.Read(), TestOperations.Register);
        await using var reads = new PublicSearchScenario(fleet.Forge, fleet.Request.RepositoryId);
        await fleet.RunAsync(new() { FirstPublication = reads.FirstPublicationAsync, Replacement = reads.ReplacementAsync, Deletion = reads.DeletionAsync });
    }
}
