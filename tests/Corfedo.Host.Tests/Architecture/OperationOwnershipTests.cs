using Corfedo.Runtime.Execution;

namespace Corfedo.Host.Tests.Architecture;

/// <summary>
/// Every operation handler lives in the assembly and namespace of an area, and each area namespace in one assembly. Only setup and recovery
/// operations run in a setup system scope.
/// </summary>
[Trait("Category", "Unit")]
public sealed class OperationOwnershipTests
{
    [Fact]
    public void Every_catalogued_handler_lives_in_an_area()
    {
        var requests = AreaMap.ProductOperations.ToArray();
        Assert.NotEmpty(requests);
        var handlers = AreaMap.Handlers(requests);
        Assert.Empty(requests.Where(request => !handlers.ContainsKey(request)).Select(request => request.FullName));
        var misplaced = handlers.Values.Distinct().Where(handler => AreaMap.AreaOf(handler) is not { } area || !area.Contains(handler))
            .Select(handler => $"{handler.FullName} in {handler.Assembly.GetName().Name}").Order().ToArray();
        Assert.True(misplaced.Length == 0, "Handlers outside an area:\n" + string.Join('\n', misplaced));
    }

    [Fact]
    public void Each_area_namespace_occurs_in_exactly_one_assembly()
    {
        var spread = AreaMap.Areas.SelectMany(area => AreaMap.Types
                .Where(type => AreaMap.AreaOf(type) == area && type.Assembly.GetName().Name != area.Assembly)
                .Select(type => $"{area.Name}: {type.FullName} in {type.Assembly.GetName().Name}"))
            .Order().ToArray();
        Assert.True(spread.Length == 0, "Area namespaces in another assembly:\n" + string.Join('\n', spread));
    }

    [Fact]
    public void Only_setup_actor_operations_declare_a_setup_system_scope()
    {
        var declared = Corfedo.Generated.Operations.Create().Operations.Where(operation => operation.SetupSystemScope).ToArray();
        Assert.NotEmpty(declared);
        var handlers = AreaMap.Handlers(declared.Select(operation => operation.Request));
        var misplaced = declared
            .Where(operation => operation is not { Kind: OperationKind.Actor, Resource: OperationResource.Actor, IsStream: false }
                || !handlers.TryGetValue(operation.Request, out var handler) || handler.Assembly.GetName().Name != "Corfedo.Features"
                || !Area.InNamespace(handler.Namespace, "Corfedo.Features.Access.Setup"))
            .Select(operation => operation.Id).Order().ToArray();
        Assert.True(misplaced.Length == 0, "Setup system scope outside the setup area's actor operations:\n" + string.Join('\n', misplaced));
    }
}
