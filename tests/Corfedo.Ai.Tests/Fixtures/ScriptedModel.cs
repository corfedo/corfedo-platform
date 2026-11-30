using System.Runtime.CompilerServices;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Providers;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Tests.Fixtures;

/// <summary>
/// A scripted model provider: each model call takes the next scripted response, and every request is recorded. A response can hold its
/// stream open until released or cancelled. Requests of subagents can be routed by their task to scripts of their own.
/// </summary>
internal sealed class ScriptedModel : IAgentModelClients, IChatClient
{
    private readonly Queue<Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>> responses = new();
    private readonly List<ScriptedRequest> requests = [];
    private readonly List<(string Task, ScriptedModel Model)> routes = [];
    private readonly Lock gate = new();

    public sealed record ScriptedRequest
    {
        public required IReadOnlyList<ChatMessage> Messages { get; init; }
        public required ChatOptions Options { get; init; }
    }

    public IReadOnlyList<ScriptedRequest> Requests { get { lock (gate) return [.. requests]; } }

    /// <summary>Completes when a call starts streaming a held response.</summary>
    public TaskCompletionSource HeldCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>An answer; without <paramref name="reported"/> the response carries no usage.</summary>
    public ScriptedModel Answer(string text, ChatFinishReason? finish = null, long input = 100, long output = 20, bool reported = true) =>
        Add(cancellationToken => Stream(cancellationToken, [.. Chunks(text), reported ? Usage(finish ?? ChatFinishReason.Stop, input, output)
            : new ChatResponseUpdate(ChatRole.Assistant, "") { FinishReason = finish ?? ChatFinishReason.Stop }]));

    public ScriptedModel Call(params (string Name, Dictionary<string, object?> Arguments)[] calls) => Call(null, calls);

    /// <summary>Tool calls; with <paramref name="release"/> the stream holds after its text until the task completes.</summary>
    public ScriptedModel Call(Task? release, params (string Name, Dictionary<string, object?> Arguments)[] calls) => Call(release, 100, calls);

    /// <summary>Tool calls of a response that reports <paramref name="input"/> input tokens.</summary>
    public ScriptedModel Call(long input, params (string Name, Dictionary<string, object?> Arguments)[] calls) => Call(null, input, calls);

    private ScriptedModel Call(Task? release, long input, (string Name, Dictionary<string, object?> Arguments)[] calls) =>
        Add(cancellationToken => Stream(cancellationToken, [
            new ChatResponseUpdate(ChatRole.Assistant, "Looking."),
            new ChatResponseUpdate(ChatRole.Assistant, [.. calls.Select((call, index) => new FunctionCallContent($"provider-{index}", call.Name, call.Arguments))]),
            Usage(ChatFinishReason.ToolCalls, input, 10)], release));

    /// <summary>Streams some text, then holds the stream until it is cancelled or <paramref name="release"/> completes.</summary>
    public ScriptedModel Hold(Task? release = null, Action? started = null) => Add(cancellationToken => HeldAsync(release, started, cancellationToken));

    public ScriptedModel Fail(Exception error) => Add(_ => Throw(error));

    /// <summary>
    /// Sends the requests of a subagent with this task to <paramref name="model"/>, which records them. The latest user message that is a
    /// routed task decides, so a forked subagent, whose request also holds its parent's messages, takes its own route.
    /// </summary>
    public ScriptedModel Route(string task, ScriptedModel model)
    {
        lock (gate) routes.Add((task, model));
        return this;
    }

    private ScriptedModel Add(Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> response)
    {
        lock (gate) responses.Enqueue(response);
        return this;
    }

    public static AgentModelFacts Facts { get; } = new() { ContextWindow = 200_000, MaximumOutputTokens = 128_000 };

    /// <summary>The facts of the model every instance calls, subagents included.</summary>
    public AgentModelFacts ModelFacts { get; init; } = Facts;

    public ValueTask<AgentModel> GetAsync(AgentModelTarget target, CancellationToken cancellationToken) => ValueTask.FromResult(new AgentModel(this, ModelFacts));

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> next;
        ChatMessage[] request = [.. messages];
        ScriptedModel? route;
        lock (gate)
            route = request.Reverse().Where(x => x.Role == ChatRole.User).Select(x => routes.FirstOrDefault(r => x.Text.EndsWith(AgentRequests.DelegatedTask(r.Task, []), StringComparison.Ordinal)).Model)
                .FirstOrDefault(x => x is not null);
        if (route is not null) return route.GetStreamingResponseAsync(request, options, cancellationToken);
        lock (gate)
        {
            requests.Add(new() { Messages = request, Options = options!.Clone() });
            next = responses.Count > 0 ? responses.Dequeue() : throw new InvalidOperationException("The script has no further response.");
        }
        return next(cancellationToken);
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }

    private static IEnumerable<ChatResponseUpdate> Chunks(string text)
    {
        for (var offset = 0; offset < text.Length; offset += 7)
            yield return new ChatResponseUpdate(ChatRole.Assistant, text.Substring(offset, Math.Min(7, text.Length - offset)));
    }

    private static ChatResponseUpdate Usage(ChatFinishReason finish, long input, long output) =>
        new(ChatRole.Assistant, [new UsageContent(new() { InputTokenCount = input, OutputTokenCount = output })]) { FinishReason = finish };

    private async IAsyncEnumerable<ChatResponseUpdate> Stream([EnumeratorCancellation] CancellationToken cancellationToken, ChatResponseUpdate[] updates,
        Task? release = null)
    {
        foreach (var update in updates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return update;
            if (release is null) continue;
            HeldCallStarted.TrySetResult();
            await release.WaitAsync(cancellationToken);
            release = null;
        }
    }

    private async IAsyncEnumerable<ChatResponseUpdate> HeldAsync(Task? release, Action? started, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return new ChatResponseUpdate(ChatRole.Assistant, "Partial ");
        started?.Invoke();
        HeldCallStarted.TrySetResult();
        await (release ?? Task.Delay(Timeout.Infinite, cancellationToken)).WaitAsync(cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, "answer.");
        yield return Usage(ChatFinishReason.Stop, 100, 20);
    }

#pragma warning disable CS1998 // The script throws when the stream is first read.
    private static async IAsyncEnumerable<ChatResponseUpdate> Throw(Exception error)
    {
        throw error;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }
#pragma warning restore CS1998
}
