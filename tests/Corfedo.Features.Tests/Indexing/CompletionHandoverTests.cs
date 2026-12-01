using Corfedo.Troupe.Testing;
using Corfedo.Engine.Protocol.V1;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Indexing;

[Trait("Category", "Integration")]
public sealed class CompletionHandoverTests
{
    // Receipt ownership survives each injected fault; replay converges to exactly one accepted completion.
    [Theory]
    [InlineData("queue-expiry")]
    [InlineData("storage-retry")]
    [InlineData("rpc-before-commit")]
    [InlineData("rpc-after-commit")]
    public async Task Receipt_owns_completion_across_the_qualified_fault_boundaries(string scenario)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true);
        var fault = new CompletionLeaseFault(scenario, forge);
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, fault.Rollback, forge.Identity, builder =>
        {
            forge.ConfigureControl(builder);
            builder.TestServices(ProfileHost.Owner, services => services.AddSingleton(fault)
                .Configure<Grpc.AspNetCore.Server.GrpcServiceOptions>(options => options.Interceptors.Add<CompletionLeaseFault>()));
        }, observed: forge.Observation.ConnectionString, files: forge.ControlFiles);
        fault.Control = control;
        var (_, completion) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        async Task<CompleteBuildResponse> Report()
        {
            try { return await client.CompleteBuildAsync(completion, control.Headers(), deadline: DateTime.UtcNow.AddSeconds(30)); }
            catch when (fault.Finished.Task.IsFaulted) { await fault.Finished.Task; throw; }
        }
        if (scenario.StartsWith("rpc-", StringComparison.Ordinal))
            Assert.Equal(StatusCode.Unavailable, (await Assert.ThrowsAsync<RpcException>(Report)).StatusCode);
        else Assert.Equal(CompletionDecision.Received, (await Report()).Decision);
        Assert.Contains((await Report()).Decision, new[] { CompletionDecision.Received, CompletionDecision.AlreadyAccepted });
        await fault.Finished.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        await fault.AssertAcceptedAsync();
        Assert.Equal(CompletionDecision.AlreadyAccepted, (await Report()).Decision);
    }
}
