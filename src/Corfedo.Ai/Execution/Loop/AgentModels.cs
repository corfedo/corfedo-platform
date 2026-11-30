using System.Text;
using System.Text.Json;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Ai.Providers;
using Corfedo.Ai.Providers.Connectivity;
using Corfedo.Data.Entities.Ai;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Execution.Loop;

/// <summary>The provider connection and model one agent instance calls.</summary>
public sealed record AgentModelTarget
{
    public required Guid TenantId { get; init; }
    public required Guid ProviderConnectionId { get; init; }
    public required string Model { get; init; }
}

/// <summary>Creates the model of a provider connection; provider differences stay behind it.</summary>
public interface IAgentModelClients
{
    ValueTask<AgentModel> GetAsync(AgentModelTarget target, CancellationToken cancellationToken);
}

/// <summary>The provider endpoint and model a reasoning continuation was produced by; it is sent back only to them.</summary>
public sealed record AgentReasoningScope
{
    public required AiProviderKind Provider { get; init; }
    public required string Endpoint { get; init; }
    public required string Model { get; init; }
}

/// <summary>A stored reasoning continuation in a request; the model converts it to its provider's form.</summary>
public sealed class AgentReasoningContent(string continuation) : AIContent
{
    public string Continuation { get; } = continuation;
}

/// <summary>One content block of a model response, in response order.</summary>
public abstract record AgentModelPart;

public sealed record AgentTextPart : AgentModelPart
{
    public required string Text { get; init; }
}

/// <summary>An opaque reasoning continuation in the provider-specific form its model converts back.</summary>
public sealed record AgentReasoningPart : AgentModelPart
{
    public required string Continuation { get; init; }
}

public sealed record AgentToolCallPart : AgentModelPart
{
    public required string Name { get; init; }
    public required string Arguments { get; init; }
}

/// <summary>A completed model response: its content in order, finish reason, normalized usage and any cost the provider reported.</summary>
public sealed record AgentModelResponse
{
    public required IReadOnlyList<AgentModelPart> Parts { get; init; }
    public ChatFinishReason? Finish { get; init; }
    public AgentUsage Usage { get; init; } = new();
    public decimal? ReportedCost { get; init; }
}

/// <summary>
/// A model call target over its chat client. The loop is provider-agnostic: a provider model prepares requests (reasoning continuations,
/// cache breakpoints, request options), reads its responses into ordered parts with normalized usage, and maps provider failures to
/// <see cref="AgentModelException"/>. This base reads any chat client generically and returns no reasoning.
/// </summary>
public class AgentModel(IChatClient client, AgentModelFacts facts)
{
    public AgentModelFacts Facts { get; } = facts;

    /// <summary>The scope reasoning continuations of this model are bound to; null when it returns none.</summary>
    public virtual AgentReasoningScope? Reasoning => null;

    /// <summary>Streams one call; text deltas reach <paramref name="text"/> as they arrive.</summary>
    public async Task<AgentModelResponse> StreamAsync(IReadOnlyList<ChatMessage> messages, ChatOptions options, Func<string, ValueTask> text,
        CancellationToken cancellationToken)
    {
        var reader = CreateReader();
        var request = Prepare(messages);
        var configured = Configure(options);
        try
        {
            await foreach (var update in client.GetStreamingResponseAsync(request, configured, cancellationToken))
            {
                reader.Add(update);
                if (reader.TextDelta(update) is { Length: > 0 } delta) await text(delta);
            }
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && (Raised(error) ?? Failure(error)) is { } failure) { throw failure; }
        return reader.Complete();
    }

    /// <summary>The provider request messages; the base drops reasoning continuations.</summary>
    protected virtual IReadOnlyList<ChatMessage> Prepare(IReadOnlyList<ChatMessage> messages) =>
        [.. messages.Select(message => message.Contents.Any(x => x is AgentReasoningContent)
            ? Without<AgentReasoningContent>(message) : message)];

    protected virtual ChatOptions Configure(ChatOptions options) => options;

    protected virtual AgentResponseReader CreateReader() => new();

    /// <summary>The provider failure an exception represents, or null when it is not a provider failure.</summary>
    protected virtual AgentModelException? Failure(Exception error) => error switch
    {
        // A retry policy that saw several failed attempts reports them together; the last one decides.
        AggregateException { InnerExceptions.Count: > 0 } attempts => Failure(attempts.InnerExceptions[^1]),
        // The caller's token is not cancelled here, so a cancellation is a client or network timeout of the SDK.
        OperationCanceledException => new("provider_unavailable", transient: true, "The provider did not respond in time.", error),
        HttpRequestException or IOException or TimeoutException => new("provider_unavailable", transient: true, "The provider connection failed.", error),
        _ => null
    };

    // A failure raised below the SDK, such as a blocked connection, arrives wrapped in its HTTP and SDK exceptions.
    private static AgentModelException? Raised(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            switch (error)
            {
                case AgentModelException failure: return failure;
                case ProviderEndpointBlockedException blocked: return new("provider_endpoint_blocked", transient: false, blocked.Message, blocked);
                case ProviderCredentialRejectedException rejected: return new("provider_authentication", transient: false, rejected.Message, rejected);
            }
        return null;
    }

    /// <summary>A copy of the message without contents of type <typeparamref name="T"/>.</summary>
    protected static ChatMessage Without<T>(ChatMessage message) where T : AIContent =>
        new(message.Role, [.. message.Contents.Where(x => x is not T)]) { AuthorName = message.AuthorName };

    /// <summary>Maps an HTTP status of a provider response to a failure: rate limiting, overload and server errors are transient.</summary>
    protected internal static AgentModelException StatusFailure(int status, Exception error) => status switch
    {
        401 or 403 => new("provider_authentication", transient: false, "The provider rejected the credentials.", error),
        429 => new("provider_rate_limited", transient: true, "The provider is rate limiting requests.", error),
        408 or 409 or >= 500 => new("provider_unavailable", transient: true, "The provider is unavailable.", error),
        _ => new("provider_rejected", transient: false, $"The provider rejected the request ({status}).", error)
    };
}

/// <summary>
/// Reads one streamed response into ordered parts. Consecutive text joins one part; function calls, usage and the finish reason are read
/// from the chat contents.
/// </summary>
public class AgentResponseReader
{
    private readonly List<AgentModelPart> parts = [];
    private readonly StringBuilder text = new();

    protected AgentUsage Usage { get; set; } = new();
    protected ChatFinishReason? Finish { get; set; }
    protected decimal? ReportedCost { get; set; }

    public virtual void Add(ChatResponseUpdate update)
    {
        foreach (var content in update.Contents) Add(content);
        if (update.FinishReason is { } finish) Finish = finish;
    }

    /// <summary>The answer text an update adds.</summary>
    public virtual string? TextDelta(ChatResponseUpdate update) => update.Text;

    protected virtual void Add(AIContent content)
    {
        switch (content)
        {
            case TextContent { Text.Length: > 0 } delta: AppendText(delta.Text); break;
            case FunctionCallContent call:
                AddPart(new AgentToolCallPart { Name = call.Name, Arguments = JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>()) });
                break;
            case UsageContent usage: Usage = Normalize(usage.Details); break;
            case ErrorContent { ErrorCode: "Refusal" } refusal: AppendText(refusal.Message); break;
            // An error the provider streams ends the response; the attempt is recovered, within the consecutive recovery limit.
            case ErrorContent failure: throw new AgentModelException("provider_unavailable", transient: true, "The provider ended the response with an error.");
        }
    }

    protected void AppendText(string delta) => text.Append(delta);

    protected void AddPart(AgentModelPart part)
    {
        FlushText();
        parts.Add(part);
    }

    /// <summary>Usage with total input tokens, including cache reads and writes.</summary>
    protected static AgentUsage Normalize(UsageDetails details) => new()
    {
        InputTokens = details.InputTokenCount, OutputTokens = details.OutputTokenCount, CacheReadTokens = details.CachedInputTokenCount,
        CacheWriteTokens = details.AdditionalCounts?.TryGetValue("CacheCreationInputTokens", out var written) == true ? written : null,
        ReasoningTokens = details.ReasoningTokenCount
    };

    public virtual AgentModelResponse Complete()
    {
        FlushText();
        return new() { Parts = [.. parts], Finish = Finish, Usage = Usage, ReportedCost = ReportedCost };
    }

    /// <summary>Ends the current text part, so the next text starts a new one.</summary>
    protected void FlushText()
    {
        if (text.Length == 0) return;
        parts.Add(new AgentTextPart { Text = text.ToString() });
        text.Clear();
    }
}

/// <summary>
/// A provider failure with its category. A transient failure (rate limiting, overload, an interrupted connection) ends the attempt and
/// the instance is recovered; a deterministic one (authentication, configuration, a rejected request) fails the instance.
/// </summary>
public sealed class AgentModelException(string category, bool transient, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Category { get; } = category;
    public bool Transient { get; } = transient;
}
