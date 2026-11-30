using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Host.Tests.Architecture;

/// <summary>
/// Registration code of the domain and channel projects is inside a component or in <c>internal</c> helpers of the component's project: no
/// public <c>Add*</c>, <c>Map*</c> or <c>Use*</c> extension on the service collection, the endpoint route builder or the application builder.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RegistrationExtensionTests
{
    private static readonly string[] Assemblies =
    [
        "Corfedo.Runtime", "Corfedo.Identity", "Corfedo.Features", "Corfedo.Intelligence", "Corfedo.Ai", "Corfedo.Channel.Web", "Corfedo.Channel.Api",
        "Corfedo.Channel.Mcp", "Corfedo.Channel.Integrations",
    ];

    private static readonly Type[] Builders = [typeof(IServiceCollection), typeof(IEndpointRouteBuilder), typeof(IApplicationBuilder)];

    [Fact]
    public void Registration_extensions_are_not_public()
    {
        var found = Assemblies.SelectMany(name => Assembly.Load(new AssemblyName(name)).GetExportedTypes())
            .Where(type => type is { IsAbstract: true, IsSealed: true })
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(method => method.IsDefined(typeof(ExtensionAttribute), false) && Registration(method))
            .Select(method => $"{method.DeclaringType!.FullName}.{method.Name}").ToHashSet();
        Assert.True(found.Count == 0, "Public registration extensions:\n" + string.Join('\n', found.Order(StringComparer.Ordinal)));
    }

    private static bool Registration(MethodInfo method) => method.Name is ['A', 'd', 'd', ..] or ['M', 'a', 'p', ..] or ['U', 's', 'e', ..]
        && Builders.Any(builder => builder.IsAssignableFrom(method.GetParameters()[0].ParameterType));
}
