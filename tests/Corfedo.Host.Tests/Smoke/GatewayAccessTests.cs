using Corfedo.Contracts.Access;
using Corfedo.Client.Transport;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Testing.Hosting.EndToEnd;

namespace Corfedo.Host.Tests.Smoke;

[Trait("Category", "Smoke")]
public sealed class GatewayAccessTests
{
    [Fact(Explicit = true)]
    public async Task Every_Gateway_replica_rejects_forged_browser_identity_over_mTLS()
    {
        await using var platform = await PlatformEnvironment.StartAsync();
        foreach (var replica in await platform.StartRoleAsync("gateway", 2))
        {
            using var channel = WorkloadCalls.Channel(new Uri($"https://localhost:{replica.GetMappedPublicPort(8443)}"), platform.Workload("web"), platform.Root);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken); timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var failure = await Assert.ThrowsAsync<OperationFailure>(async () => await new RemoteGateway(new TestRoute(channel, platform.Workload("web"), PlatformRole.Web, PlatformRole.Gateway),
                    Corfedo.Host.Composition.PlatformProfiles.Wire(Corfedo.Generated.Operations.Methods()))
                .InvokeAsync(new GetTenantAccessRequest(), new()
            { Selection = ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = DelegatedPermissions.ActiveAll, ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30),
                ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser,
                    Origin = InvocationChannel.Browser, CredentialReference = Guid.NewGuid() } }, timeout.Token));
            Assert.Equal(FailureCode.PermissionDenied, failure.Code); Assert.Equal("Current product access is required.", failure.Message);
        }
    }
}
