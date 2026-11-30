using System.Collections.Frozen;

namespace Corfedo.Runtime.Execution;

/// <summary>The generated operations of one compilation, indexed by request type and by identifier.</summary>
public sealed class OperationCatalogue
{
    private readonly FrozenDictionary<Type, OperationDescriptor> _byType;
    private readonly FrozenDictionary<string, OperationDescriptor> _byId;

    public OperationCatalogue(IEnumerable<OperationDescriptor> operations)
    {
        var all = operations.ToArray();
        _byType = all.ToFrozenDictionary(x => x.Request);
        _byId = all.ToFrozenDictionary(x => x.Id, StringComparer.Ordinal);
    }

    public IEnumerable<OperationDescriptor> Operations => _byType.Values;
    public OperationDescriptor? Find(Type request) => _byType.GetValueOrDefault(request);
    public OperationDescriptor? Find(string id) => _byId.GetValueOrDefault(id);
}
