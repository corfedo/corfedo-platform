using System.Reflection;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;

namespace Corfedo.Host.Tests.Architecture;

/// <summary>
/// An exposed operation declares its request and result, and the product types among their generic arguments, in Corfedo.Contracts. Any other
/// operation declared there is used by another area or a public channel. An operation declared outside Contracts sits in its handler's area,
/// and only that area refers to its request, apart from the generated catalogue and Host commands that run <c>Operator</c> system operations
/// in the command process. References are read from signatures, generic constraints, local variables and method bodies
/// (<see cref="AreaMap.Referenced"/>).
/// </summary>
[Trait("Category", "Unit")]
public sealed class OperationContractPlacementTests
{
    private static readonly Assembly Contracts = typeof(IGateway).Assembly;

    private static readonly OperationDescriptor[] Operations = Corfedo.Generated.Operations.Create().Operations
        .Where(operation => AreaMap.ProductAssemblies.Contains(operation.Request.Assembly)).ToArray();

    private static readonly IReadOnlyDictionary<Type, Type> Handlers = AreaMap.Handlers(Operations.Select(operation => operation.Request));

    private static readonly Lazy<Uses> References = new(Scan);

    [Fact]
    public void Exposed_operations_declare_their_request_and_result_in_contracts()
    {
        var exposed = Operations.Where(operation => operation.Exposure != 0).ToArray();
        Assert.NotEmpty(exposed);
        var outside = exposed.SelectMany(operation => new[] { operation.Request, Result(operation.Request) }
                .SelectMany(type => AreaMap.Parts(type).Where(part => AreaMap.ProductAssemblies.Contains(part.Assembly)).Prepend(type))
                .Where(type => type.Assembly != Contracts)
                .Select(type => $"{operation.Id}: {type.FullName} in {type.Assembly.GetName().Name}"))
            .Distinct().Order().ToArray();
        Assert.True(outside.Length == 0, "Exposed operation types outside Corfedo.Contracts:\n" + string.Join('\n', outside));
    }

    [Fact]
    public void Unexposed_operations_in_contracts_are_used_by_another_area_or_a_public_channel()
    {
        Assert.NotEmpty(Operations);
        var shared = Operations.Where(operation => operation.Request.Assembly == Contracts && operation.Exposure == 0).ToArray();
        var uses = References.Value;
        var local = shared.Where(operation => Handlers.TryGetValue(operation.Request, out var handler)
                && !uses.Users(operation.Request).Any(user => Consumer(user, AreaMap.AreaOf(handler))))
            .Select(operation => $"{operation.Id}: {operation.Request.FullName}, used only in {AreaMap.AreaOf(Handlers[operation.Request])?.Name ?? "no area"}")
            .Order().ToArray();
        Assert.True(local.Length == 0 && uses.Unresolved.Count == 0, "Operations in Corfedo.Contracts used only by their handler's area:\n"
            + string.Join('\n', local.Concat(uses.Unresolved)));
    }

    [Fact]
    public void Operations_declared_outside_contracts_sit_in_their_handlers_area()
    {
        var local = Operations.Where(operation => operation.Request.Assembly != Contracts).ToArray();
        Assert.NotEmpty(local);
        var misplaced = local.Where(operation => !Handlers.TryGetValue(operation.Request, out var handler)
                || handler.Assembly != operation.Request.Assembly || AreaMap.AreaOf(operation.Request) is not { } area || AreaMap.AreaOf(handler) != area)
            .Select(operation => $"{operation.Id}: {operation.Request.FullName} ({AreaMap.AreaOf(operation.Request)?.Name ?? "no area"}), handled by "
                + (Handlers.GetValueOrDefault(operation.Request) is { } handler ? $"{handler.FullName} ({AreaMap.AreaOf(handler)?.Name ?? "no area"})" : "nothing"))
            .Order().ToArray();
        Assert.True(misplaced.Length == 0, "Operations outside Corfedo.Contracts and their handler's area:\n" + string.Join('\n', misplaced));
    }

    [Fact]
    public void Only_the_owning_area_refers_to_a_request_declared_outside_contracts()
    {
        var local = Operations.Where(operation => operation.Request.Assembly != Contracts && AreaMap.AreaOf(operation.Request) is not null).ToArray();
        Assert.NotEmpty(local);
        var uses = References.Value;
        var findings = local.SelectMany(operation => uses.Users(operation.Request)
                .Where(user => !Exempt(user, operation) && (user.Assembly != operation.Request.Assembly || AreaMap.PlaceOf(user) != AreaMap.AreaOf(operation.Request)))
                .Select(user => $"{user.FullName} ({AreaMap.PlaceOf(user)?.Name ?? user.Assembly.GetName().Name}) refers to {operation.Request.FullName} "
                    + $"({AreaMap.AreaOf(operation.Request)!.Name})"))
            .Order().ToArray();
        Assert.True(findings.Length == 0 && uses.Unresolved.Count == 0, "Operations outside Corfedo.Contracts used beyond their area:\n"
            + string.Join('\n', findings.Concat(uses.Unresolved)));
    }

    // An area other than the handler's, or a public channel. Host composition and its commands are no consumers: Operator operations
    // the commands run stay with their owning area.
    private static bool Consumer(Type user, Area? handlerArea) =>
        (AreaMap.AreaOf(user) is { } area && area.Contains(user) && area != handlerArea)
        || user.Assembly.GetName().Name is "Corfedo.Channel.Web" or "Corfedo.Channel.Api" or "Corfedo.Channel.Mcp";

    // The generated catalogue registers every operation; Host commands run Operator system operations in the command process.
    private static bool Exempt(Type user, OperationDescriptor operation) => user.Assembly.GetName().Name == "Corfedo.Host"
        && (user.FullName == "Corfedo.Generated.Operations"
            || (operation.Owner == PlatformRole.Operator && Area.InNamespace(user.Namespace, "Corfedo.Host.Commands")));

    private static Type Result(Type request) => request.GetInterfaces()
        .Single(contract => contract.IsGenericType && contract.GetGenericTypeDefinition() is var definition
            && (definition == typeof(IOperation<>) || definition == typeof(IStreamOperation<>)))
        .GetGenericArguments()[0];

    private sealed record Uses(IReadOnlyDictionary<Type, Type[]> ByRequest, IReadOnlyList<string> Unresolved)
    {
        public IEnumerable<Type> Users(Type request) => ByRequest.GetValueOrDefault(request) ?? [];
    }

    /// <summary>
    /// The top-level types that refer to each catalogued request. Only assemblies that hold or reference a request's assembly can refer to one;
    /// Contracts itself does not count as a user.
    /// </summary>
    private static Uses Scan()
    {
        var requests = Operations.Select(operation => operation.Request).ToHashSet();
        var holders = requests.Select(request => request.Assembly.GetName().Name).ToHashSet();
        var unresolved = new List<string>();
        var byRequest = AreaMap.ProductAssemblies
            .Where(assembly => assembly != Contracts && (holders.Contains(assembly.GetName().Name)
                || assembly.GetReferencedAssemblies().Any(reference => holders.Contains(reference.Name))))
            .SelectMany(assembly => assembly.GetTypes()).Where(type => !type.IsNested)
            .SelectMany(user => AreaMap.Referenced(user, unresolved).Where(requests.Contains).Distinct().Select(request => (User: user, Request: request)))
            .ToArray()
            .GroupBy(use => use.Request).ToDictionary(group => group.Key, group => group.Select(use => use.User).ToArray());
        return new Uses(byRequest, unresolved);
    }
}
