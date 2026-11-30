using System.Text.Json;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Providers;
using Corfedo.Ai.Providers.Connectivity;
using Corfedo.Data.Entities.Ai;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Execution.Providers.Gemini;

/// <summary>
/// Gemini models through <c>generateContent</c>. Each thought signature is a reasoning continuation that follows the text or function call it
/// was returned on, and returns on that part in later requests to the same endpoint and model; Gemini 3 rejects a turn whose function calls
/// lost their signatures.
/// </summary>
internal sealed class GeminiModel(HttpClient http, AiProviderKind provider, string endpoint, string model, AgentModelFacts facts)
    : AgentModel(new GeminiChatClient(http, endpoint, model), facts)
{
    public override AgentReasoningScope Reasoning { get; } = new() { Provider = provider, Endpoint = endpoint, Model = model };

    protected override IReadOnlyList<ChatMessage> Prepare(IReadOnlyList<ChatMessage> messages) =>
        [.. messages.Select(message => message.Contents.Any(x => x is AgentReasoningContent)
            ? new ChatMessage(message.Role, [.. message.Contents.Select(content => content is AgentReasoningContent reasoning ? Signature(reasoning) : content)])
            : message)];

    protected override AgentResponseReader CreateReader() => new SignatureReader();

    protected override AgentModelException? Failure(Exception error) => error switch
    {
        GeminiApiException { Reason: GoogleErrors.ApiKeyInvalid } => new("provider_authentication", transient: false, "The provider rejected the credentials.", error),
        GeminiApiException api => StatusFailure(api.Status, error),
        _ => base.Failure(error)
    };

    private static TextReasoningContent Signature(AgentReasoningContent reasoning)
    {
        using var document = JsonDocument.Parse(reasoning.Continuation);
        return new TextReasoningContent(null) { ProtectedData = document.RootElement.GetProperty("thoughtSignature").GetString() };
    }

    private sealed class SignatureReader : AgentResponseReader
    {
        protected override void Add(AIContent content)
        {
            if (content is not TextReasoningContent reasoning) base.Add(content);
            else if (reasoning.ProtectedData is { Length: > 0 } signature)
                AddPart(new AgentReasoningPart { Continuation = JsonSerializer.Serialize(new { thoughtSignature = signature }) });
        }
    }
}
