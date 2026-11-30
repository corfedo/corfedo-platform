using Corfedo.Testing.Hosting.EndToEnd;

namespace Corfedo.Features.Tests.Search.EndToEnd;

[Trait("Category", "EndToEnd")]
public sealed class GatewaySearchTests
{
    [Fact(Explicit = true)]
    public async Task Real_Gateway_reads_preserve_pins_replica_continuations_and_partial_execution_groups()
    {
        await using var fleet = await EngineFleetFixture.CreateAsync(EngineTestInputs.Read(), TestOperations.Register);
        await using var reads = new GatewaySearchScenario(fleet.Forge, fleet.Engine.Control, fleet.Request.RepositoryId);
        await fleet.RunAsync(new()
        {
            FirstPublication = reads.FirstPublicationAsync, Replacement = reads.ReplacementAsync,
            MissingBuilds = reads.MissingBuildsAsync, SurvivingReplica = reads.SurvivingReplicaAsync,
            MultiRepository = async additional => reads.MultiRepositoryQualification = await MultiRepositorySearchScenario.ReadAsync(fleet.Forge, fleet.Request.RepositoryId, additional),
            Deletion = reads.DeletionAsync
        });
    }
}
