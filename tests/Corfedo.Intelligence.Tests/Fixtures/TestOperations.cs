using Corfedo.Runtime.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Intelligence.Tests.Fixtures;

internal static class TestOperations
{
    /// <summary>The test-owned services of a composed host: the observer of the operations it invokes.</summary>
    public static void Register(IServiceCollection services, HostedOwners roles) => Gateway(services, roles);

    /// <summary>Captures the operations a Gateway host invokes; the composed owner hosts register the production catalogue and handlers.</summary>
    public static void Gateway(IServiceCollection services, HostedOwners roles) =>
        services.AddSingleton<IInvocationObserver, Corfedo.Testing.Application.Access.CaptureOperation>();
}
