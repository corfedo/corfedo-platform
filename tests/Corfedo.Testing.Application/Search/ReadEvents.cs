using System.Collections.Concurrent;
using Corfedo.Features.Search.History;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Testing.Application.Search;

/// <summary>
/// A read event queue that nobody records, for the handlers a test builds with <see cref="Events"/>; the process's publisher still
/// reserves their bytes.
/// </summary>
public sealed class ReadEvents
{
    private readonly ConcurrentQueue<GatewayReadCompleted> _messages = new();

    public GatewayReadCompletedQueue Queue { get; } = new();

    /// <summary>The events queued so far, in publication order.</summary>
    public ConcurrentQueue<GatewayReadCompleted> Messages
    {
        get
        {
            while (Queue.Reader.TryRead(out var message)) _messages.Enqueue(message);
            return _messages;
        }
    }

    /// <summary>Once set, the queue accepts no more events, so later publications are dropped.</summary>
    public bool Throw
    {
        get => Queue.Reader.Completion.IsCompleted;
        set { if (value) Queue.Complete(); }
    }

    /// <summary>The read events of a handler scope, publishing to this queue.</summary>
    public GatewayReadEvents Events(IServiceProvider provider) => ActivatorUtilities.CreateInstance<GatewayReadEvents>(provider, Queue);
}
