using Anthropic;
using Anthropic.Core;
using Corfedo.Ai.Providers.Catalog;

namespace Corfedo.Ai.Execution.Providers.Anthropic;

/// <summary>
/// Anthropic SDK clients over an authenticated provider HTTP client. The SDK sends no credential: setting both its API key and its auth
/// token to null keeps it from using <c>ANTHROPIC_API_KEY</c>, <c>ANTHROPIC_AUTH_TOKEN</c> or other environment credentials, and the HTTP
/// pipeline authenticates. Requests to Vertex AI are reshaped by <see cref="VertexRawPredict"/> below the SDK.
/// </summary>
internal static class AnthropicClients
{
    public static AnthropicClient Create(HttpClient http, MessagesRoute route, string endpoint) => new(new ClientOptions
    {
        HttpClient = route == MessagesRoute.VertexRawPredict ? VertexRawPredict.Client(http) : http, BaseUrl = endpoint, ApiKey = null, AuthToken = null,
        MaxRetries = ProviderModelClients.Retries
    });
}
