using System.Text;
using System.Text.Json.Nodes;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Execution.Providers.OpenAi;
using Corfedo.Ai.Providers;
using Corfedo.Ai.Providers.Catalog;
using Corfedo.Data.Entities.Ai;
using Microsoft.Extensions.AI;
using OpenAI.Chat;

namespace Corfedo.Ai.Execution.Providers.ChatCompletions;

#pragma warning disable SCME0001 // JSON patches carry the provider fields the OpenAI SDK does not model.

/// <summary>
/// Chat Completions for DeepSeek, OpenRouter and other OpenAI-compatible endpoints, with endpoint-specific reasoning round trips. DeepSeek:
/// the <c>reasoning_content</c> of each assistant turn it produced is set on the raw assistant message of later requests. OpenRouter: the
/// <c>reasoning_details</c> of each assistant message, assembled from the stream by index, are sent back unchanged and in order, and the
/// cost it reports in the usage is the call's cost. Other compatible endpoints send no reasoning back.
/// </summary>
internal sealed class ChatCompletionsModel(HttpClient http, AiProviderKind provider, string endpoint, ChatCompletionsDialect dialect, string model,
    AgentModelFacts facts)
    : AgentModel(OpenAiClients.Create(http, endpoint).GetChatClient(model).AsIChatClient(), facts)
{
    public override AgentReasoningScope? Reasoning { get; } =
        dialect == ChatCompletionsDialect.None ? null : new() { Provider = provider, Endpoint = endpoint, Model = model };

    protected override IReadOnlyList<ChatMessage> Prepare(IReadOnlyList<ChatMessage> messages) =>
        [.. messages.Select(message => message.Contents.OfType<AgentReasoningContent>().ToArray() is { Length: > 0 } reasoning ? Raw(message, reasoning) : message)];

    protected override AgentResponseReader CreateReader() => new ReasoningReader(dialect);

    protected override AgentModelException? Failure(Exception error) => OpenAiClients.Failure(error) ?? base.Failure(error);

    private ChatMessage Raw(ChatMessage message, AgentReasoningContent[] reasoning)
    {
        var stripped = Without<AgentReasoningContent>(message);
        var raw = new[] { stripped }.AsOpenAIChatMessages().Single();
        if (dialect == ChatCompletionsDialect.DeepSeek) raw.Patch.Set("$.reasoning_content"u8, string.Concat(reasoning.Select(x => x.Continuation)));
        else raw.Patch.Set("$.reasoning_details"u8, BinaryData.FromString(new JsonArray(
            [.. reasoning.SelectMany(x => JsonNode.Parse(x.Continuation)!.AsArray().Select(detail => detail?.DeepClone()))]).ToJsonString()));
        stripped.RawRepresentation = raw;
        return stripped;
    }

    // Reasoning streams before the answer; it becomes one part ahead of the first content that follows it.
    private sealed class ReasoningReader(ChatCompletionsDialect dialect) : AgentResponseReader
    {
        private readonly StringBuilder reasoningText = new();
        private readonly SortedDictionary<int, JsonObject> details = [];

        public override void Add(ChatResponseUpdate update)
        {
            // The update's patch reads fields of its choices, though it does not report containing them.
            if (dialect == ChatCompletionsDialect.OpenRouter && update.RawRepresentation is StreamingChatCompletionUpdate raw
                && raw.Patch.TryGetJson("$.choices[0].delta.reasoning_details"u8, out var json) && JsonNode.Parse(json.Span) is JsonArray chunk)
                Merge(chunk);
            base.Add(update);
        }

        protected override void Add(AIContent content)
        {
            switch (content)
            {
                case TextReasoningContent { Text.Length: > 0 } delta when dialect == ChatCompletionsDialect.DeepSeek: reasoningText.Append(delta.Text); return;
                case TextReasoningContent: return;
                case UsageContent usage:
                    base.Add(content);
                    if (usage.RawRepresentation is ChatTokenUsage raw) Provider(raw);
                    return;
                // Reasoning chunks may carry empty text, which does not end the reasoning.
                case TextContent { Text.Length: > 0 } or FunctionCallContent: FlushReasoning(); break;
            }
            base.Add(content);
        }

        public override AgentModelResponse Complete()
        {
            FlushReasoning();
            return base.Complete();
        }

        private void FlushReasoning()
        {
            if (reasoningText.Length > 0) AddPart(new AgentReasoningPart { Continuation = reasoningText.ToString() });
            if (details.Count > 0) AddPart(new AgentReasoningPart { Continuation = new JsonArray([.. details.Values]).ToJsonString() });
            reasoningText.Clear();
            details.Clear();
        }

        // Stream chunks of one detail share its index: text fields concatenate, other fields keep their latest value.
        private void Merge(JsonArray chunk)
        {
            foreach (var node in chunk.OfType<JsonObject>())
            {
                var index = node["index"]?.GetValue<int>() ?? details.Count;
                if (!details.TryGetValue(index, out var detail))
                {
                    details[index] = (JsonObject)node.DeepClone();
                    continue;
                }
                foreach (var (name, value) in node)
                    detail[name] = name is "text" or "summary" or "data" && detail[name] is JsonValue earlier && value is JsonValue later
                        ? earlier.GetValue<string>() + later.GetValue<string>()
                        : value?.DeepClone();
            }
        }

        // Provider fields of the usage: OpenRouter's reported cost and DeepSeek's cache hits.
        private void Provider(ChatTokenUsage usage)
        {
            if (dialect == ChatCompletionsDialect.OpenRouter && usage.Patch.Contains("$.cost"u8)) ReportedCost = usage.Patch.GetDecimal("$.cost"u8);
            if (dialect == ChatCompletionsDialect.DeepSeek && Usage.CacheReadTokens is null or 0 && usage.Patch.Contains("$.prompt_cache_hit_tokens"u8))
                Usage = Usage with { CacheReadTokens = usage.Patch.GetInt64("$.prompt_cache_hit_tokens"u8) };
        }
    }
}
