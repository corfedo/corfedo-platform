using System.Text.Json;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Providers;
using Corfedo.Data.Entities.Ai;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Corfedo.Ai.Execution.Providers.OpenAi;

#pragma warning disable OPENAI001 // The Responses API surface of the OpenAI SDK and its chat client are marked for evaluation.

/// <summary>
/// OpenAI models through the Responses API, sent with <c>store: false</c> and the encrypted reasoning content included, so each reasoning
/// item returns to the next request unchanged.
/// </summary>
internal sealed class OpenAiResponsesModel(HttpClient http, AiProviderKind provider, string endpoint, string model, AgentModelFacts facts)
    : AgentModel(OpenAiClients.Create(http, endpoint).GetResponsesClient().AsIChatClient(model), facts)
{
    public override AgentReasoningScope Reasoning { get; } = new() { Provider = provider, Endpoint = endpoint, Model = model };

    protected override IReadOnlyList<ChatMessage> Prepare(IReadOnlyList<ChatMessage> messages) =>
        [.. messages.Select(message => message.Contents.Any(x => x is AgentReasoningContent)
            ? new ChatMessage(message.Role, [.. message.Contents.Select(content => content is AgentReasoningContent reasoning ? Item(reasoning) : content)])
            : message)];

    protected override ChatOptions Configure(ChatOptions options)
    {
        var configured = options.Clone();
        configured.RawRepresentationFactory = _ => new CreateResponseOptions
        {
            StoredOutputEnabled = false, IncludedProperties = { IncludedResponseProperty.ReasoningEncryptedContent }
        };
        return configured;
    }

    protected override AgentResponseReader CreateReader() => new ReasoningReader();

    protected override AgentModelException? Failure(Exception error) => OpenAiClients.Failure(error) ?? base.Failure(error);

    private static TextReasoningContent Item(AgentReasoningContent reasoning)
    {
        using var document = JsonDocument.Parse(reasoning.Continuation);
        var item = new ReasoningResponseItem([]) { EncryptedContent = document.RootElement.GetProperty("encrypted_content").GetString() };
        if (document.RootElement.GetProperty("id").GetString() is { } id) item.Id = id;
        return new TextReasoningContent(null) { RawRepresentation = item };
    }

    // A completed reasoning item carries its encrypted content; streamed summaries are not kept. An incomplete response ends with its
    // reason and usage, and a failed one is a failure; the chat client passes both on only as raw updates.
    private sealed class ReasoningReader : AgentResponseReader
    {
        public override void Add(ChatResponseUpdate update)
        {
            switch (update.RawRepresentation)
            {
                case StreamingResponseIncompleteUpdate { Response: var response }:
                    Finish = response.IncompleteStatusDetails?.Reason == ResponseIncompleteStatusReason.ContentFilter
                        ? ChatFinishReason.ContentFilter : ChatFinishReason.Length;
                    if (response.Usage is { } usage)
                        Usage = new()
                        {
                            InputTokens = usage.InputTokenCount, OutputTokens = usage.OutputTokenCount,
                            CacheReadTokens = usage.InputTokenDetails?.CachedTokenCount, ReasoningTokens = usage.OutputTokenDetails?.ReasoningTokenCount
                        };
                    break;
                case StreamingResponseFailedUpdate:
                    throw new AgentModelException("provider_unavailable", transient: true, "The provider failed the response.");
            }
            base.Add(update);
        }

        protected override void Add(AIContent content)
        {
            if (content is not TextReasoningContent reasoning) base.Add(content);
            else if (reasoning.ProtectedData is { Length: > 0 } encrypted)
                AddPart(new AgentReasoningPart
                {
                    Continuation = JsonSerializer.Serialize(new
                    {
                        id = reasoning.AdditionalProperties?.TryGetValue("reasoningItemId", out var id) == true ? id?.ToString() : null,
                        encrypted_content = encrypted
                    })
                });
        }
    }
}
