using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Access;

[Trait("Category", "Integration")]
public sealed class AuditRetentionReadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The tenant read shows the deployment's audit retention to those who may change settings, and no retention when none is configured.
    [Fact]
    public async Task Settings_writers_read_the_deployment_retention()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        using (var host = await StartAsync(fixture, new Dictionary<string, string?> { ["Audit:Retention"] = "30.00:00:00" }))
        {
            Assert.Equal(new TenantAuditRetention { Retention = TimeSpan.FromDays(30) }, (await Invoke(host, fixture.Authority)).AuditRetention);
            Assert.Null((await Invoke(host, member)).AuditRetention);
        }
        using (var host = await StartAsync(fixture))
            Assert.Equal(new TenantAuditRetention(), (await Invoke(host, fixture.Authority)).AuditRetention);
    }

    private static async Task<GetTenantAccessResponse> Invoke(IHost host, InvocationAuthority authority) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(new GetTenantAccessRequest(),
            new TrustedInvocation(AccessTransport.TestSender(), authority), Ct);

    private static async Task<IHost> StartAsync(IdentityFixture fixture, IReadOnlyDictionary<string, string?>? configuration = null)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, configuration: configuration);
        await host.StartAsync(Ct);
        return host;
    }
}
