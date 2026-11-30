using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Host.Tests.Architecture;

/// <summary>
/// Options, background services, event handlers and endpoint classes live in a place of the area map, in that place's assembly, and
/// outside the public channels invoke only operations their own area owns. An invocation is a request the type's own methods, lambdas or
/// state machines construct; requests built by helper types it calls are not followed.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AreaPlacementTests
{
    private static readonly IReadOnlyDictionary<Type, Area> OperationAreas = OwningAreas();

    [Fact]
    public void Options_live_in_a_place_of_the_area_map() =>
        AssertPlaced("Options", AreaMap.Types.Where(type => type is { IsClass: true, IsAbstract: false } && type.Name.EndsWith("Options", StringComparison.Ordinal)
            && !typeof(Attribute).IsAssignableFrom(type)));

    [Fact]
    public void Background_services_live_in_the_area_of_their_operations() =>
        AssertPlaced("Background services", AreaMap.Types.Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IHostedService).IsAssignableFrom(type)));

    [Fact]
    public void Event_handlers_live_in_the_area_of_their_operations() =>
        AssertPlaced("Event handlers", AreaMap.Types.Where(EventHandler));

    [Fact]
    public void Endpoint_classes_live_in_the_area_of_their_operations() =>
        AssertPlaced("Endpoint classes", AreaMap.Types.Where(type => MapsEndpoints(type) || GrpcService(type)));

    private static void AssertPlaced(string kind, IEnumerable<Type> types)
    {
        var candidates = types.ToArray();
        Assert.NotEmpty(candidates);
        var findings = candidates.Select(Finding).OfType<string>().Order().ToArray();
        Assert.True(findings.Length == 0, kind + " outside their place:\n" + string.Join('\n', findings));
    }

    private static string? Finding(Type type)
    {
        if (AreaMap.PlaceOf(type) is not { } place) return $"{type.FullName} ({type.Assembly.GetName().Name}): its namespace is no place of the area map";
        if (!place.Contains(type)) return $"{type.FullName} ({type.Assembly.GetName().Name}): {place.Name} lives in {place.Assembly}";
        // The public channels invoke every area's operations on behalf of their callers.
        if (place.Assembly is "Corfedo.Channel.Web" or "Corfedo.Channel.Api" or "Corfedo.Channel.Mcp") return null;
        var others = AreaMap.Constructed(type).Select(OperationAreas.GetValueOrDefault).OfType<Area>().Where(owner => owner != place).Distinct().ToArray();
        return others.Length == 0 ? null : $"{type.FullName} ({place.Name}): invokes operations of {string.Join(", ", others.Select(owner => owner.Name).Order())}";
    }

    private static Dictionary<Type, Area> OwningAreas()
    {
        var handlers = AreaMap.Handlers(AreaMap.ProductOperations);
        return handlers.Where(pair => AreaMap.AreaOf(pair.Value) is not null).ToDictionary(pair => pair.Key, pair => AreaMap.AreaOf(pair.Value)!);
    }

    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static bool EventHandler(Type type) => type is { IsClass: true } && type.GetInterfaces().Any(i => i.IsGenericType
        && i.GetGenericTypeDefinition() == typeof(Corfedo.Runtime.Scheduling.Events.IEventHandler<>));

    private static bool MapsEndpoints(Type type) => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)
        .Any(method => method.Name.StartsWith("Map", StringComparison.Ordinal) && method.GetParameters() is [var first, ..]
            && (typeof(IEndpointRouteBuilder).IsAssignableFrom(first.ParameterType) || first.ParameterType == typeof(WebApplication)));

    // A gRPC service derives from a generated service base, which carries the binding attribute.
    private static bool GrpcService(Type type) => type is { IsClass: true, IsAbstract: false } && type.BaseType is { } baseType
        && baseType.GetCustomAttributes(false).Any(attribute => attribute.GetType().Name == "BindServiceMethodAttribute");
}
