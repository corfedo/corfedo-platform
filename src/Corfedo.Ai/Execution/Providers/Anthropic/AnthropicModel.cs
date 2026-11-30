using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using Anthropic.Models;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Providers;
using Corfedo.Ai.Providers.Catalog;
using Corfedo.Data.Entities.Ai;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Execution.Providers.Anthropic;

/// <summary>
/// Anthropic Messages through the SDK's chat client. Responses are read from the raw stream events block by block, so thinking blocks keep
/// their position and signature and return unchanged on later requests to the same endpoint and model; editing or reordering them would
/// invalidate them. Cache breakpoints sit after the tools, after the system prompt and on the latest message.
/// </summary>
internal sealed class AnthropicModel(HttpClient http, AiProviderKind provider, MessagesRoute route, string endpoint, string model, AgentModelFacts facts)
    : AgentModel(AnthropicClients.Create(http, route, endpoint).AsIChatClient(model), facts)
{
    public override AgentReasoningScope Reasoning { get; } = new() { Provider = provider, Endpoint = endpoint, Model = model };

    protected override IReadOnlyList<ChatMessage> Prepare(IReadOnlyList<ChatMessage> messages)
    {
        var prepared = messages.Select(message => message.Contents.Any(x => x is AgentReasoningContent)
            ? new ChatMessage(message.Role, [.. message.Contents.Select(content => content is AgentReasoningContent reasoning ? Thinking(reasoning) : content)])
            : message).ToList();
        for (var index = 0; index < prepared.Count; index++)
        {
            var message = prepared[index];
            var cached = message.Role == ChatRole.System || index == prepared.Count - 1;
            if (!cached || message.Contents.Count == 0 || message.Contents[^1] is TextReasoningContent) continue;
            // The breakpoint marks a copy, so the shared history keeps no provider options.
            prepared[index] = new ChatMessage(message.Role, [.. message.Contents.SkipLast(1), Cached(message.Contents[^1])]);
        }
        return prepared;
    }

    protected override ChatOptions Configure(ChatOptions options)
    {
        if (options.Tools is not { Count: > 0 } tools || tools[^1] is not AIFunctionDeclaration last) return options;
        var configured = options.Clone();
        configured.Tools = [.. tools.SkipLast(1), new CachedDeclaration(last)];
        return configured;
    }

    protected override AgentResponseReader CreateReader() => new BlockReader();

    protected override AgentModelException? Failure(Exception error) => error switch
    {
        AnthropicApiException api => StatusFailure((int)api.StatusCode, error),
        AnthropicSseException { ErrorType: ErrorType.OverloadedError or ErrorType.RateLimitError or ErrorType.ApiError or ErrorType.TimeoutError } =>
            new("provider_unavailable", transient: true, "The provider interrupted the response.", error),
        AnthropicSseException => new("provider_rejected", transient: false, "The provider ended the response with an error.", error),
        AnthropicIOException => new("provider_unavailable", transient: true, "The provider connection failed.", error),
        _ => base.Failure(error)
    };

    private static TextReasoningContent Thinking(AgentReasoningContent reasoning)
    {
        using var document = JsonDocument.Parse(reasoning.Continuation);
        var block = document.RootElement;
        ContentBlockParam raw = block.GetProperty("type").GetString() == "redacted_thinking"
            ? new RedactedThinkingBlockParam { Data = block.GetProperty("data").GetString()! }
            : new ThinkingBlockParam { Thinking = block.GetProperty("thinking").GetString()!, Signature = block.GetProperty("signature").GetString()! };
        return new TextReasoningContent(null) { RawRepresentation = raw };
    }

    private static AIContent Cached(AIContent content)
    {
        var copy = content switch
        {
            TextContent text => new TextContent(text.Text),
            FunctionResultContent result => new FunctionResultContent(result.CallId, result.Result),
            FunctionCallContent call => new FunctionCallContent(call.CallId, call.Name, call.Arguments),
            _ => content
        };
        return copy.WithCacheControl(new CacheControlEphemeral());
    }

    // The last tool declaration with a cache breakpoint after it.
    private sealed class CachedDeclaration(AIFunctionDeclaration inner) : AIFunctionDeclaration
    {
        public override string Name => inner.Name;
        public override string Description => inner.Description;
        public override JsonElement JsonSchema => inner.JsonSchema;
        public override JsonElement? ReturnJsonSchema => inner.ReturnJsonSchema;
        public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } =
            new Dictionary<string, object?> { [nameof(Tool.CacheControl)] = new CacheControlEphemeral() };
    }

    // Assembles each content block from its start, delta and stop events; usage and the finish reason come from the chat updates.
    private sealed class BlockReader : AgentResponseReader
    {
        private sealed class Block(string type, string? text = null, string? signature = null)
        {
            public string Type { get; } = type;
            // Text, thinking or tool input JSON, as streamed.
            public StringBuilder Text { get; } = new(text);
            public StringBuilder Signature { get; } = new(signature);
            public string? Data { get; init; }
            public string? Name { get; init; }
        }

        private readonly Dictionary<long, Block> blocks = [];

        public override void Add(ChatResponseUpdate update)
        {
            foreach (var usage in update.Contents.OfType<UsageContent>()) Usage = Normalize(usage.Details);
            if (update.FinishReason is { } finish) Finish = finish;
            if (update.RawRepresentation is not RawMessageStreamEvent { Value: { } value }) return;
            switch (value)
            {
                case RawContentBlockStartEvent start:
                    blocks[start.Index] = start.ContentBlock.Value switch
                    {
                        TextBlock text => Started(new Block("text"), text.Text),
                        ThinkingBlock thinking => new Block("thinking", thinking.Thinking, thinking.Signature),
                        RedactedThinkingBlock redacted => new Block("redacted_thinking") { Data = redacted.Data },
                        // Input arrives as JSON deltas; a start that already carries it keeps it.
                        ToolUseBlock tool => new Block("tool_use", tool.Input.Count == 0 ? null : JsonSerializer.Serialize(tool.Input)) { Name = tool.Name },
                        _ => new Block("other")
                    };
                    break;
                case RawContentBlockDeltaEvent delta when blocks.TryGetValue(delta.Index, out var block):
                    switch (delta.Delta.Value)
                    {
                        case TextDelta text: block.Text.Append(text.Text); AppendText(text.Text); break;
                        case ThinkingDelta thinking: block.Text.Append(thinking.Thinking); break;
                        case SignatureDelta signature: block.Signature.Append(signature.Signature); break;
                        case InputJsonDelta input: block.Text.Append(input.PartialJson); break;
                    }
                    break;
                case RawContentBlockStopEvent stop when blocks.Remove(stop.Index, out var ended):
                    switch (ended.Type)
                    {
                        case "text": FlushText(); break;
                        case "thinking":
                            AddPart(new AgentReasoningPart
                            {
                                Continuation = JsonSerializer.Serialize(new { type = "thinking", thinking = ended.Text.ToString(), signature = ended.Signature.ToString() })
                            });
                            break;
                        case "redacted_thinking":
                            AddPart(new AgentReasoningPart { Continuation = JsonSerializer.Serialize(new { type = "redacted_thinking", data = ended.Data }) });
                            break;
                        case "tool_use":
                            AddPart(new AgentToolCallPart { Name = ended.Name!, Arguments = Arguments(ended.Text.ToString()) });
                            break;
                    }
                    break;
            }
        }

        // Input cut off at the output limit is not a JSON object; like the OpenAI clients, the call then has no arguments, and its
        // validation tells the model.
        private static string Arguments(string input)
        {
            try
            {
                if (input.Length > 0 && JsonNode.Parse(input) is JsonObject) return input;
            }
            catch (JsonException) { }
            return "{}";
        }

        private Block Started(Block block, string text)
        {
            block.Text.Append(text);
            AppendText(text);
            return block;
        }

        // Text is streamed from the raw text deltas, which the chat updates repeat.
        public override string? TextDelta(ChatResponseUpdate update) =>
            update.RawRepresentation is RawMessageStreamEvent { Value: RawContentBlockDeltaEvent { Delta.Value: TextDelta text } } ? text.Text : null;
    }
}
