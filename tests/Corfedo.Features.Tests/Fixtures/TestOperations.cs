using Corfedo.Runtime.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Fixtures;

internal static class TestOperations
{
    /// <summary>Adds this assembly's test operations to the catalogue of a composed host.</summary>
    public static void Operations(Microsoft.Extensions.Hosting.IHostApplicationBuilder builder) => Corfedo.Testing.Hosting.Composition.TestOperationCatalogue.Add(builder,
        typeof(TestOperations).Assembly, Corfedo.Generated.Operations.AddCatalogue, Corfedo.Generated.Operations.AddHandlers);

    /// <summary>The test-owned services of a composed host: the observer of the operations it invokes.</summary>
    public static void Register(IServiceCollection services, HostedOwners roles) => Gateway(services, roles);

    /// <summary>Captures the operations a Gateway host invokes; the composed owner hosts register the production catalogue and handlers.</summary>
    public static void Gateway(IServiceCollection services, HostedOwners roles) =>
        services.AddSingleton<IInvocationObserver, Corfedo.Testing.Application.Access.CaptureOperation>();
}
