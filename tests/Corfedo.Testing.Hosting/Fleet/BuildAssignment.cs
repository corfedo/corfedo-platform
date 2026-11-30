using Corfedo.Engine.Protocol.V1;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Corfedo.Features.Engine;

namespace Corfedo.Testing.Hosting.Fleet;

public static class BuildAssignment
{
    public static async Task<(RegisterNodeRequest Node, CompleteBuildRequest Input)> AssignAsync(ForgeTestFixture forge, EngineControlFixture control)
    {
        var input = await forge.CreateBuildRequestAsync();
        await forge.Gateway(false).InvokeAsync(input, forge.Identity.Authority);
        var registration = EngineControlFixture.Registration();
        await control.Client.RegisterNodeAsync(registration, control.Headers());
        var assignment = Assert.Single((await control.ClaimUntilAssignedAsync(new() { Node = registration.Node, AvailableSlots = 1 })).Assignments);
        var files = control.Artifacts; files.Content = assignment.Content.Clone(); files.Prefix = assignment.OutputKeyPrefix;
        var artifacts = files.Shards().Concat([files.Write(ArtifactKind.Dependencies)]);
        return (registration, new CompleteBuildRequest { Authority = new() { Node = registration.Node.Clone(), Build = assignment.Content.Build },
            CompletionId = EngineGuid.ToBytes(Guid.NewGuid()), Manifest = files.Manifest(artifacts, datasets: true) });
    }
}
