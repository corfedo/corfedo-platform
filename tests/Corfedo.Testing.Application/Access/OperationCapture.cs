using System.Collections.Concurrent;
using Corfedo.Runtime.Execution;

namespace Corfedo.Testing.Application.Access;

public sealed class OperationCapture
{
    public ConcurrentDictionary<Type, byte> Requests { get; } = new();
}

/// <summary>Records executed actor operations and steps, and scopes database command capture to each operation.</summary>
public sealed class CaptureOperation(OperationCapture? capture = null) : IInvocationObserver
{
    public IDisposable? Begin(OperationDescriptor descriptor)
    {
        var request = Corfedo.Testing.Postgres.DatabaseCommandCapture.BeginRequest();
        if (descriptor.Kind != OperationKind.System) capture?.Requests.TryAdd(descriptor.Request, 0);
        return request;
    }
}
