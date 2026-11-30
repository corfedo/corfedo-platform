using Corfedo.Contracts.Execution;

namespace Corfedo.Tools.Tests;

/// <summary>A Gateway that answers each operation type with a given function and records the operations it received.</summary>
internal sealed class FakeGateway : IGateway
{
    private readonly Dictionary<Type, Func<object, object>> _answers = [];
    public List<object> Received { get; } = [];

    public FakeGateway On<TRequest, TResponse>(Func<TRequest, TResponse> answer) where TRequest : IOperation<TResponse>
    {
        _answers[typeof(TRequest)] = request => answer((TRequest)request)!;
        return this;
    }

    public T Last<T>() => Received.OfType<T>().Last();

    public ValueTask<T> InvokeAsync<T>(IOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default)
    {
        Received.Add(operation);
        return _answers.TryGetValue(operation.GetType(), out var answer) ? ValueTask.FromResult((T)answer(operation))
            : throw new InvalidOperationException($"No answer for {operation.GetType().Name}.");
    }

    public IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ToolResult> CallAsync(string name, string arguments) => ToolCalls.CallAsync(this, name, arguments, null!, CancellationToken.None);
}
