using Corfedo.Contracts.Execution;
using Corfedo.Features.Search.Reads;
using Corfedo.Runtime.Execution;

namespace Corfedo.Features.Tests.Search.Reads;

[Trait("Category", "Unit")]
public sealed class ReadAdmittedOperationTests
{
    // An operation bypasses the Gateway operation limit exactly when its handler, directly or through its collaborators, enters a read
    // admission lane.
    [Fact]
    public void Read_admitted_operations_are_exactly_those_whose_handlers_enter_read_admission()
    {
        var handlers = typeof(ReadAdmission).Assembly.GetTypes().Where(type => !type.IsAbstract)
            .SelectMany(type => type.GetInterfaces().Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IOperationHandler<,>))
                .Select(i => (Request: i.GetGenericArguments()[0], Handler: type)))
            .ToDictionary(x => x.Request, x => x.Handler);
        var operations = Corfedo.Generated.Operations.Create().Operations
            .Where(x => x is { Owner: PlatformRole.Gateway, Kind: OperationKind.Actor, IsStream: false } && handlers.ContainsKey(x.Request)).ToArray();
        var expected = operations.Where(x => EntersReadAdmission(handlers[x.Request], [])).Select(x => x.Id).Order().ToArray();
        Assert.NotEmpty(expected);
        Assert.Equal(expected, operations.Where(x => x.ReadAdmitted).Select(x => x.Id).Order().ToArray());
    }

    private static bool EntersReadAdmission(Type type, HashSet<Type> visited) =>
        typeof(ReadAdmission).IsAssignableFrom(type) || (type.Assembly == typeof(ReadAdmission).Assembly && visited.Add(type)
            && type.GetConstructors().SelectMany(c => c.GetParameters()).Any(p => EntersReadAdmission(p.ParameterType, visited)));
}
