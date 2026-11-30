using Corfedo.Runtime.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Integrations.Tests.Fixtures;

internal static class TestOperations
{
    /// <summary>Captures the operations a Gateway host invokes; the composed owner hosts register the production catalogue and handlers.</summary>
    public static void Gateway(IServiceCollection services, HostedOwners roles) =>
        services.AddSingleton<IInvocationObserver, Corfedo.Testing.Application.Access.CaptureOperation>();
}
