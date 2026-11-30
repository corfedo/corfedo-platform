using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Microsoft.Extensions.DependencyInjection;
using MessagePack;

namespace Corfedo.Runtime.Tests.Execution;

[Operation("test.probe", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[MessagePackObject]
public record ProbeRequest : IOperation<ProbeResponse>;
[MessagePackObject]
public record ProbeResponse { [Key(0)] public Guid CorrelationId { get; init; } }
[Operation("test.inactive_probe", PlatformRole.AiApi)]
[RequiresActor]
public record InactiveProbe : IOperation<Guid>;
public sealed class ProbeHandler(InvocationContext context, OperationAccess access) : IOperationHandler<ProbeRequest, ProbeResponse>
{
    public ValueTask<ProbeResponse> Handle(ProbeRequest request, CancellationToken cancellationToken)
    {
        access.RecordActor();
        return ValueTask.FromResult(new ProbeResponse { CorrelationId = context.Authority.Provenance.CorrelationId });
    }
}
public sealed class UnregisteredProvider;
public sealed class InactiveHandler(UnregisteredProvider provider) : IOperationHandler<InactiveProbe, Guid>
{
    public ValueTask<Guid> Handle(InactiveProbe request, CancellationToken cancellationToken) { GC.KeepAlive(provider); return ValueTask.FromResult(Guid.Empty); }
}
[Trait("Category", "Unit")]
public class InvocationTests
{
    [Fact]
    public async Task Generated_registration_does_not_resolve_inactive_handlers()
    {
        using var host = InvokerServices.Build(new([PlatformRole.Gateway]));
        var provider = host.Services;
        var authority = new InvocationAuthority { Selection = Corfedo.Contracts.Authorization.ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = Corfedo.Contracts.Authorization.DelegatedPermissions.ActiveAll, ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser } };
        Assert.Equal(authority.Provenance.CorrelationId, (await provider.GetRequiredService<OperationInvoker>().InvokeAsync(new ProbeRequest(), new(InvokerServices.Sender, authority), TestContext.Current.CancellationToken)).CorrelationId);
        Assert.Null(provider.GetService<InactiveHandler>());
    }
}
