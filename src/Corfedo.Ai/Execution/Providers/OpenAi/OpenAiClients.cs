using System.ClientModel;
using System.ClientModel.Primitives;
using Corfedo.Ai.Execution.Loop;
using OpenAI;

namespace Corfedo.Ai.Execution.Providers.OpenAi;

/// <summary>
/// OpenAI SDK clients over an authenticated provider HTTP client, and the provider failures of their responses. The SDK's authentication
/// policy adds nothing, so it never reads <c>OPENAI_API_KEY</c>; the HTTP pipeline authenticates.
/// </summary>
internal static class OpenAiClients
{
    // The time to the response headers; reasoning models can take minutes before their first output.
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromMinutes(10);

#pragma warning disable OPENAI001 // The constructor taking an authentication policy is marked for evaluation.
    public static OpenAIClient Create(HttpClient http, string endpoint) =>
        new(PipelineAuthentication.Instance, new OpenAIClientOptions
        {
            Endpoint = new Uri(endpoint), Transport = new HttpClientPipelineTransport(http), RetryPolicy = new ClientRetryPolicy(ProviderModelClients.Retries),
            NetworkTimeout = NetworkTimeout
        });
#pragma warning restore OPENAI001

    private sealed class PipelineAuthentication : AuthenticationPolicy
    {
        public static readonly PipelineAuthentication Instance = new();
        public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) =>
            ProcessNext(message, pipeline, currentIndex);
        public override ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) =>
            ProcessNextAsync(message, pipeline, currentIndex);
    }

    public static AgentModelException? Failure(Exception error) => error switch
    {
        // Status 0: no response arrived.
        ClientResultException { Status: 0 } => new("provider_unavailable", transient: true, "The provider connection failed.", error),
        ClientResultException result => AgentModel.StatusFailure(result.Status, error),
        _ => null
    };
}
