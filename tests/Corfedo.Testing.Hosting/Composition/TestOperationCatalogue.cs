using System.Reflection;
using Corfedo.Client.Transport;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Troupe.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Testing.Hosting.Composition;

/// <summary>A test assembly's own operations added to the catalogue that a composed host registers.</summary>
public static class TestOperationCatalogue
{
    /// <summary>The test owner name of the added operations: <c>test:operations</c> in the manifest.</summary>
    public const string Owner = "operations";

    /// <summary>
    /// Adds the operations that <paramref name="assembly"/> declares: the composed catalogue and its wire methods are replaced by ones with the
    /// test operations added, and the test operations' handlers are test-owned additions. <paramref name="catalogue"/> and
    /// <paramref name="handlers"/> are the test assembly's generated registrations, which also cover referenced production operations; only the
    /// test assembly's own entries are taken from them.
    /// </summary>
    public static void Add(IHostApplicationBuilder builder, Assembly assembly, Action<IServiceCollection> catalogue,
        Action<IServiceCollection, PlatformRole> handlers)
    {
        var generated = new ServiceCollection();
        catalogue(generated);
        foreach (var owner in Enum.GetValues<PlatformRole>()) handlers(generated, owner);
        var operations = Instance<OperationCatalogue>(generated).Operations.Where(operation => operation.Request.Assembly == assembly).ToArray();
        builder.ReplaceForTest<OperationCatalogue>(Owner, ServiceDescriptor.Singleton(
            new OperationCatalogue(Instance<OperationCatalogue>(builder.Services).Operations.Concat(operations))));
        var composed = Instance<OperationMethods>(builder.Services);
        builder.ReplaceForTest<OperationMethods>(Owner, ServiceDescriptor.Singleton(new OperationMethods(composed.SchemaHash,
            composed.Methods.Concat(Instance<OperationMethods>(generated).Methods.Where(method => method.Request.Assembly == assembly)))));
        var own = generated.Where(service => service.ImplementationType?.Assembly == assembly).DistinctBy(service => service.ImplementationType).ToArray();
        builder.TestServices(Owner, services => { foreach (var service in own) services.Add(service); });
    }

    private static T Instance<T>(IServiceCollection services) where T : class =>
        (T)services.Single(service => service.ServiceType == typeof(T) && !service.IsKeyedService).ImplementationInstance!;
}
