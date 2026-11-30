using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Execution.Providers.Anthropic;
using Corfedo.Ai.Execution.Providers.ChatCompletions;
using Corfedo.Ai.Execution.Providers.Connections;
using Corfedo.Ai.Execution.Providers.Gemini;
using Corfedo.Ai.Execution.Providers.OpenAi;
using Corfedo.Ai.Providers;
using Corfedo.Ai.Providers.Catalog;
using Corfedo.Ai.Providers.Connectivity;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Execution;

namespace Corfedo.Ai.Execution.Providers;

/// <summary>
/// The models of tenant provider connections, by protocol: Anthropic Messages, the OpenAI Responses API, Chat Completions with the
/// service's dialect, or Gemini generateContent. Requests are authenticated by the connection's credential in the HTTP pipeline. The model
/// clients retry rate limiting, overload and server errors with backoff, honouring Retry-After, under the same admitted call.
/// </summary>
public sealed class ProviderModelClients(OperationInvoker invoker, ProviderHttp http, EntraTokens entra, GoogleTokens google, ProviderEgress egress,
    TimeProvider time) : IAgentModelClients
{
    // Attempts after the first that the model clients make for a retryable failure before the call fails as transient.
    internal const int Retries = 3;

    public async ValueTask<AgentModel> GetAsync(AgentModelTarget target, CancellationToken cancellationToken)
    {
        var connection = await invoker.InvokeSystemAsync(new ResolveProviderConnection { TenantId = target.TenantId, ProviderConnectionId = target.ProviderConnectionId, Model = target.Model }, cancellationToken)
            ?? throw new AgentModelException("provider_unavailable", transient: false, "The provider connection does not exist.");
        if (!connection.Enabled) throw new AgentModelException("provider_disabled", transient: false, "The provider connection is disabled.");
        var service = ProviderServices.Of(connection.Settings.Kind);
        var endpoint = ProviderEndpoints.ModelCalls(connection.Settings, connection.Protocol, egress);
        var client = http.Client(ProviderAuthentication.ForModelCalls(connection.Settings, connection.Protocol, connection.Credential, entra, google, time));
        return connection.Protocol switch
        {
            AiProviderProtocolKind.AnthropicMessages => new AnthropicModel(client, service.Kind, service.MessagesRoute, endpoint, target.Model, connection.Facts),
            AiProviderProtocolKind.OpenAiResponses => new OpenAiResponsesModel(client, service.Kind, endpoint, target.Model, connection.Facts),
            AiProviderProtocolKind.ChatCompletions => new ChatCompletionsModel(client, service.Kind, endpoint, service.Dialect, target.Model, connection.Facts),
            AiProviderProtocolKind.Gemini => new GeminiModel(client, service.Kind, endpoint, target.Model, connection.Facts),
            _ => throw new ArgumentOutOfRangeException(nameof(target), connection.Protocol, "Unknown provider protocol.")
        };
    }
}
