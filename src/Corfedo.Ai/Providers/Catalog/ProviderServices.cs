using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Providers.Catalog;

/// <summary>
/// How a service lists its models: Anthropic's paged <c>/v1/models</c>, <c>/models</c> (with OpenRouter's key check), Amazon Bedrock's
/// foundation models and inference profiles, or the Gemini API's paged <c>/v1beta/models</c>. Microsoft Foundry's model calls name
/// deployments, which its data plane does not list, so its <c>/openai/v1/models</c> only checks the credential and lists nothing. Google Vertex
/// AI has no list of the models a project may call, so listing the project's endpoints in the location checks the credential and the project.
/// </summary>
public enum ModelListEndpoint { AnthropicModels, OpenAiModels, OpenRouterModels, BedrockModels, FoundryCheck, GeminiModels, VertexCheck }

/// <summary>The header an API key travels in: <c>x-api-key</c>, a bearer token, Azure's <c>api-key</c> or Google's <c>x-goog-api-key</c>.</summary>
public enum ProviderKeyHeader { XApiKey, Bearer, ApiKey, GoogApiKey }

/// <summary>The reasoning round trip of a Chat Completions endpoint; none sends no reasoning back.</summary>
public enum ChatCompletionsDialect { None, DeepSeek, OpenRouter }

/// <summary>
/// How Anthropic Messages requests reach the service: unchanged, or in Vertex AI's shape, with the model in the path
/// (<c>:streamRawPredict</c>) and the API version in the body.
/// </summary>
public enum MessagesRoute { Anthropic, VertexRawPredict }

/// <summary>The AWS Signature Version 4 scope of a service's requests: the signing name and the settings' Region.</summary>
public sealed record AwsSigning
{
    public required string Service { get; init; }
    public required Func<AiProviderSettings, string> Region { get; init; }
}

/// <summary>
/// One service of the catalog: its protocols (the first is the default when there is one), credential kinds, endpoints, model listing, API key
/// header, cloud credential scopes, Anthropic Messages route and Chat Completions dialect.
/// </summary>
/// <remarks>
/// Model calls go to the endpoint followed by the protocol's path. The endpoint is either entered in the settings (an OpenAI-compatible base
/// URL), or the service's endpoint: fixed, or derived from the settings (per protocol where a protocol has its own host), and replaced by the
/// deployment's override when one is configured. The model list uses its own endpoint when the service has one, also replaced by the
/// override, else the service's endpoint. A resource path derived from the settings follows the endpoint of model calls and the model list,
/// so an override replaces only the host.
/// </remarks>
public sealed record ProviderService
{
    public required AiProviderKind Kind { get; init; }
    public required IReadOnlyList<AiProviderProtocolKind> Protocols { get; init; }
    public required IReadOnlyList<AiProviderCredentialKind> Credentials { get; init; }
    public Func<AiProviderSettings, string>? ServiceEndpoint { get; init; }
    public Func<AiProviderSettings, string>? SettingsEndpoint { get; init; }
    // Protocols served by another host than the service endpoint's.
    public IReadOnlyDictionary<AiProviderProtocolKind, Func<AiProviderSettings, string>> ProtocolEndpoints { get; init; } =
        new Dictionary<AiProviderProtocolKind, Func<AiProviderSettings, string>>();
    public Func<AiProviderSettings, string>? ResourcePath { get; init; }
    public IReadOnlyDictionary<AiProviderProtocolKind, string> ProtocolPaths { get; init; } = new Dictionary<AiProviderProtocolKind, string>();
    public Func<AiProviderSettings, string>? ModelListBase { get; init; }
    public required ModelListEndpoint ModelList { get; init; }
    public required ProviderKeyHeader KeyHeader { get; init; }
    // Protocols whose model calls carry the API key in another header than the service's.
    public IReadOnlyDictionary<AiProviderProtocolKind, ProviderKeyHeader> ProtocolKeyHeaders { get; init; } =
        new Dictionary<AiProviderProtocolKind, ProviderKeyHeader>();
    public AwsSigning? Signing { get; init; }
    /// <summary>The scope of the Entra ID access tokens a service principal requests for the service's calls.</summary>
    public string? EntraScope { get; init; }
    /// <summary>The scope of the Google access tokens a service account key requests for the service's calls.</summary>
    public string? GoogleScope { get; init; }
    public MessagesRoute MessagesRoute { get; init; }
    public ChatCompletionsDialect Dialect { get; init; }

    /// <summary>The requested protocol, or the service's only protocol when none is requested.</summary>
    public AiProviderProtocolKind Protocol(AiProviderProtocolKind? requested) => requested switch
    {
        null when Protocols.Count == 1 => Protocols[0],
        null => throw new OperationFailure(FailureCode.InvalidArgument, "This provider serves several protocols; choose one."),
        { } protocol when Protocols.Contains(protocol) => protocol,
        _ => throw new OperationFailure(FailureCode.InvalidArgument, "This provider does not serve that protocol.")
    };

    public void RequireCredential(AiProviderCredentialKind kind)
    {
        if (!Credentials.Contains(kind)) throw new OperationFailure(FailureCode.InvalidArgument, "This provider does not accept that credential.");
    }
}

/// <summary>The services, protocols and credential kinds a connection may combine. Nothing else names services.</summary>
public static class ProviderServices
{
    private static readonly IReadOnlyDictionary<AiProviderKind, ProviderService> Services = new ProviderService[]
    {
        new()
        {
            Kind = AiProviderKind.Anthropic, Protocols = [AiProviderProtocolKind.AnthropicMessages], Credentials = [AiProviderCredentialKind.ApiKey],
            ServiceEndpoint = _ => "https://api.anthropic.com", ModelList = ModelListEndpoint.AnthropicModels, KeyHeader = ProviderKeyHeader.XApiKey
        },
        new()
        {
            Kind = AiProviderKind.OpenAi, Protocols = [AiProviderProtocolKind.OpenAiResponses], Credentials = [AiProviderCredentialKind.ApiKey],
            ServiceEndpoint = _ => "https://api.openai.com/v1", ModelList = ModelListEndpoint.OpenAiModels, KeyHeader = ProviderKeyHeader.Bearer
        },
        new()
        {
            Kind = AiProviderKind.DeepSeek, Protocols = [AiProviderProtocolKind.ChatCompletions], Credentials = [AiProviderCredentialKind.ApiKey],
            ServiceEndpoint = _ => "https://api.deepseek.com", ModelList = ModelListEndpoint.OpenAiModels, KeyHeader = ProviderKeyHeader.Bearer,
            Dialect = ChatCompletionsDialect.DeepSeek
        },
        new()
        {
            Kind = AiProviderKind.OpenRouter, Protocols = [AiProviderProtocolKind.ChatCompletions], Credentials = [AiProviderCredentialKind.ApiKey],
            ServiceEndpoint = _ => "https://openrouter.ai/api/v1", ModelList = ModelListEndpoint.OpenRouterModels, KeyHeader = ProviderKeyHeader.Bearer,
            Dialect = ChatCompletionsDialect.OpenRouter
        },
        new()
        {
            Kind = AiProviderKind.OpenAiCompatible, Protocols = [AiProviderProtocolKind.ChatCompletions], Credentials = [AiProviderCredentialKind.ApiKey],
            SettingsEndpoint = settings => ((OpenAiCompatibleProviderSettings)settings).BaseUrl, ModelList = ModelListEndpoint.OpenAiModels,
            KeyHeader = ProviderKeyHeader.Bearer
        },
        // Every protocol is served by the Region's bedrock-runtime endpoint, which accepts cross-Region inference profile IDs; models are listed
        // through the bedrock control plane. A Bedrock API key goes in x-api-key on the Anthropic route and as a bearer token elsewhere.
        new()
        {
            Kind = AiProviderKind.Bedrock,
            Protocols = [AiProviderProtocolKind.AnthropicMessages, AiProviderProtocolKind.OpenAiResponses, AiProviderProtocolKind.ChatCompletions],
            Credentials = [AiProviderCredentialKind.ApiKey, AiProviderCredentialKind.AwsAccessKey],
            ServiceEndpoint = settings => $"https://bedrock-runtime.{Region(settings)}.amazonaws.com",
            ProtocolPaths = new Dictionary<AiProviderProtocolKind, string>
            {
                [AiProviderProtocolKind.AnthropicMessages] = "/anthropic",
                [AiProviderProtocolKind.OpenAiResponses] = "/openai/v1",
                [AiProviderProtocolKind.ChatCompletions] = "/openai/v1"
            },
            ModelListBase = settings => $"https://bedrock.{Region(settings)}.amazonaws.com", ModelList = ModelListEndpoint.BedrockModels,
            KeyHeader = ProviderKeyHeader.Bearer,
            ProtocolKeyHeaders = new Dictionary<AiProviderProtocolKind, ProviderKeyHeader> { [AiProviderProtocolKind.AnthropicMessages] = ProviderKeyHeader.XApiKey },
            Signing = new() { Service = "bedrock", Region = Region }
        },
        // The OpenAI protocols use the resource's openai.azure.com host, which Azure OpenAI and Foundry resources both have; Claude models are
        // served under /anthropic on the Foundry host only. An API key goes in api-key, and in x-api-key on the Anthropic route.
        new()
        {
            Kind = AiProviderKind.Foundry,
            Protocols = [AiProviderProtocolKind.AnthropicMessages, AiProviderProtocolKind.OpenAiResponses, AiProviderProtocolKind.ChatCompletions],
            Credentials = [AiProviderCredentialKind.ApiKey, AiProviderCredentialKind.AzureServicePrincipal],
            ServiceEndpoint = settings => $"https://{Resource(settings)}.openai.azure.com",
            ProtocolEndpoints = new Dictionary<AiProviderProtocolKind, Func<AiProviderSettings, string>>
            {
                [AiProviderProtocolKind.AnthropicMessages] = settings => $"https://{Resource(settings)}.services.ai.azure.com"
            },
            ProtocolPaths = new Dictionary<AiProviderProtocolKind, string>
            {
                [AiProviderProtocolKind.AnthropicMessages] = "/anthropic",
                [AiProviderProtocolKind.OpenAiResponses] = "/openai/v1",
                [AiProviderProtocolKind.ChatCompletions] = "/openai/v1"
            },
            ModelList = ModelListEndpoint.FoundryCheck, KeyHeader = ProviderKeyHeader.ApiKey,
            ProtocolKeyHeaders = new Dictionary<AiProviderProtocolKind, ProviderKeyHeader> { [AiProviderProtocolKind.AnthropicMessages] = ProviderKeyHeader.XApiKey },
            EntraScope = "https://ai.azure.com/.default"
        },
        // The Gemini API serves generateContent and its model list under /v1beta, which carries thought signatures and the current fields.
        new()
        {
            Kind = AiProviderKind.Gemini, Protocols = [AiProviderProtocolKind.Gemini], Credentials = [AiProviderCredentialKind.ApiKey],
            ServiceEndpoint = _ => "https://generativelanguage.googleapis.com",
            ProtocolPaths = new Dictionary<AiProviderProtocolKind, string> { [AiProviderProtocolKind.Gemini] = "/v1beta" },
            ModelList = ModelListEndpoint.GeminiModels, KeyHeader = ProviderKeyHeader.GoogApiKey
        },
        // Calls go to the location's host, or the global one, under the project and location; Google models are served under
        // /publishers/google and Claude models under /publishers/anthropic.
        new()
        {
            Kind = AiProviderKind.Vertex, Protocols = [AiProviderProtocolKind.Gemini, AiProviderProtocolKind.AnthropicMessages],
            Credentials = [AiProviderCredentialKind.GoogleServiceAccountKey],
            ServiceEndpoint = settings => Location(settings) == "global" ? "https://aiplatform.googleapis.com" : $"https://{Location(settings)}-aiplatform.googleapis.com",
            ResourcePath = settings => $"/v1/projects/{((VertexProviderSettings)settings).ProjectId}/locations/{Location(settings)}",
            ProtocolPaths = new Dictionary<AiProviderProtocolKind, string>
            {
                [AiProviderProtocolKind.Gemini] = "/publishers/google",
                [AiProviderProtocolKind.AnthropicMessages] = "/publishers/anthropic"
            },
            ModelList = ModelListEndpoint.VertexCheck, KeyHeader = ProviderKeyHeader.Bearer,
            GoogleScope = "https://www.googleapis.com/auth/cloud-platform", MessagesRoute = MessagesRoute.VertexRawPredict
        }
    }.ToDictionary(x => x.Kind);

    public static ProviderService Of(AiProviderKind kind) =>
        Services.TryGetValue(kind, out var service) ? service : throw new ArgumentOutOfRangeException(nameof(kind));

    private static string Region(AiProviderSettings settings) => ((BedrockProviderSettings)settings).Region;
    private static string Resource(AiProviderSettings settings) => ((FoundryProviderSettings)settings).Resource;
    private static string Location(AiProviderSettings settings) => ((VertexProviderSettings)settings).Location;
}
