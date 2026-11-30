using System.Text.Json;
using Corfedo.Engine.Protocol.V1;
using Grpc.Core;
using Grpc.Core.Interceptors;

namespace Corfedo.Testing.Hosting.EndToEnd;

/// <summary>Records the first readiness parts that report failures, for the run's diagnostics.</summary>
internal sealed class EngineFleetReadinessTrace(string root) : Interceptor
{
    private readonly SemaphoreSlim _write = new(1, 1);
    private int _reports;
    public override Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(IAsyncStreamReader<TRequest> requestStream,
        ServerCallContext context, ClientStreamingServerMethod<TRequest, TResponse> continuation) =>
        continuation(new Traced<TRequest>(requestStream, this), context);

    private async Task WriteAsync(ReadinessPart part, CancellationToken cancellationToken)
    {
        if (!part.Artifacts.Any(a => a.State == PlacementState.Failed)) return;
        await _write.WaitAsync(cancellationToken);
        try
        {
            if (_reports++ < 20) await File.AppendAllTextAsync(Path.Combine(root, "fleet-readiness-failures.jsonl"), JsonSerializer.Serialize(new
            {
                node = part.Node.NodeId, revision = part.SnapshotRevision,
                artifacts = part.Artifacts.Select(a => new { id = a.ArtifactId, state = a.State.ToString(), diagnostics = a.Diagnostics.Select(d => d.Code).ToArray() })
                    .ToArray()
            }) + "\n", cancellationToken);
        }
        finally { _write.Release(); }
    }

    private sealed class Traced<T>(IAsyncStreamReader<T> inner, EngineFleetReadinessTrace trace) : IAsyncStreamReader<T>
    {
        public T Current => inner.Current;
        public async Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            var next = await inner.MoveNext(cancellationToken);
            if (next && inner.Current is ReadinessPart part) await trace.WriteAsync(part, cancellationToken);
            return next;
        }
    }
}
