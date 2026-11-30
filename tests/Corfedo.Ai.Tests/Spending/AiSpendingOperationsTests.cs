using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Corfedo.Testing.Audit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Ai.Tests.Spending;

[Trait("Category", "Integration")]
public sealed class AiSpendingOperationsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // An override replaces the default actor limit in either direction; usage reports committed spend of the UTC month.
    [Fact]
    public async Task Limits_overrides_and_usage_follow_the_tenant_settings()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await AiTestData.SeedAsync(fixture, price: 1m);
        var month = new DateOnly(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1);
        await using (var db = fixture.TenantDb())
        {
            db.AiActorMonthlySpend.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.OtherActor, Month = month, Amount = 3m });
            db.AiTenantMonthlySpend.Add(new() { TenantId = fixture.Tenant, Month = month, Amount = 3m });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        var revision = (await Invoke(host, new SetAiSpendingLimitsRequest { TenantMonthlyLimit = 100m, ActorMonthlyLimit = 2m, ExpectedRevision = 0 }, fixture.Authority)).Revision;
        Assert.Equal(1, revision);
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, new SetAiSpendingLimitsRequest { ExpectedRevision = 0 }, fixture.Authority))).Code);
        var usage = await Invoke(host, new GetAiActorUsageRequest(), member);
        Assert.Equal((3m, 2m, false), (usage.Actor.Amount, usage.Actor.Limit, usage.TenantLimitReached));

        await Invoke(host, new SetAiActorLimitRequest { ActorId = fixture.OtherActor, MonthlyLimit = 10m }, fixture.Authority);
        Assert.Equal(10m, (await Invoke(host, new GetAiActorUsageRequest(), member)).Actor.Limit);
        Assert.Equal([new AiActorLimit { ActorId = fixture.OtherActor, MonthlyLimit = 10m }],
            (await Invoke(host, new ListAiActorLimitsRequest(), fixture.Authority)).Overrides);
        Assert.Equal(10m, (await Invoke(host, new GetAiActorLimitRequest { ActorId = fixture.OtherActor }, fixture.Authority)).MonthlyLimit);
        Assert.Null((await Invoke(host, new GetAiActorLimitRequest { ActorId = fixture.Actor }, fixture.Authority)).MonthlyLimit);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, new GetAiActorLimitRequest { ActorId = fixture.OtherActor }, member))).Code);
        await Invoke(host, new SetAiActorLimitRequest { ActorId = fixture.OtherActor }, fixture.Authority);
        Assert.Equal(2m, (await Invoke(host, new GetAiActorUsageRequest(), member)).Actor.Limit);
        Assert.Null((await Invoke(host, new GetAiActorLimitRequest { ActorId = fixture.OtherActor }, fixture.Authority)).MonthlyLimit);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, new SetAiActorLimitRequest { ActorId = Guid.NewGuid(), MonthlyLimit = 1m }, fixture.Authority))).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, new GetAiTenantUsageRequest(), member))).Code);
        var tenant = (await Invoke(host, new GetAiTenantUsageRequest(), fixture.Authority)).Tenant;
        Assert.Equal((3m, 100m, new DateTimeOffset(month.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)), (tenant.Amount, tenant.Limit, tenant.MonthStart));

        await Invoke(host, new SetAiInstructionsRequest { Instructions = "Answer briefly.", ExpectedRevision = revision }, fixture.Authority);
        var settings = await Invoke(host, new GetAiSettingsRequest(), fixture.Authority);
        Assert.Equal(("Answer briefly.", 2L), (settings.Instructions, settings.Revision));
        await using var check = fixture.TenantDb();
        Assert.Equal(["ai.limits.changed", "ai.limits.changed", "ai.limits.changed", "ai.instructions.changed"],
            await check.AuditEvents.Where(x => x.Action.StartsWith("ai.")).OrderBy(x => x.CreatedAt).Select(x => x.Action).ToArrayAsync(Ct));
        Assert.Equal("""{"change":"set"}""", AuditJson.Canonical((await check.AuditEvents.SingleAsync(x => x.Action == "ai.instructions.changed", Ct)).Detail));
    }

    private static async Task<TResponse> Invoke<TResponse>(IHost host, IOperation<TResponse> request, InvocationAuthority authority) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(request, new TrustedInvocation(AccessTransport.TestSender(), authority), Ct);

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, profile: AccessTestHost.GatewayAndAiApi);
        await host.StartAsync(Ct);
        return host;
    }
}
