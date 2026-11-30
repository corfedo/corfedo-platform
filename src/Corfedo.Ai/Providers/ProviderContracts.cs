using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Providers;

/// <summary>The one mapping between the contract and stored forms of provider settings and credentials, in each direction.</summary>
internal static class ProviderContracts
{
    public static AiProviderSettings Settings(AiProviderConnectionSettings settings) => settings switch
    {
        AnthropicConnectionSettings => new AnthropicProviderSettings(),
        OpenAiConnectionSettings => new OpenAiProviderSettings(),
        DeepSeekConnectionSettings => new DeepSeekProviderSettings(),
        OpenRouterConnectionSettings => new OpenRouterProviderSettings(),
        GeminiConnectionSettings => new GeminiProviderSettings(),
        OpenAiCompatibleConnectionSettings compatible => new OpenAiCompatibleProviderSettings { BaseUrl = compatible.BaseUrl },
        BedrockConnectionSettings bedrock => new BedrockProviderSettings { Region = bedrock.Region },
        FoundryConnectionSettings foundry => new FoundryProviderSettings { Resource = foundry.Resource },
        VertexConnectionSettings vertex => new VertexProviderSettings { ProjectId = vertex.ProjectId, Location = vertex.Location },
        _ => throw new ArgumentOutOfRangeException(nameof(settings))
    };

    public static AiProviderConnectionSettings Settings(AiProviderSettings settings) => settings switch
    {
        AnthropicProviderSettings => new AnthropicConnectionSettings(),
        OpenAiProviderSettings => new OpenAiConnectionSettings(),
        DeepSeekProviderSettings => new DeepSeekConnectionSettings(),
        OpenRouterProviderSettings => new OpenRouterConnectionSettings(),
        GeminiProviderSettings => new GeminiConnectionSettings(),
        OpenAiCompatibleProviderSettings compatible => new OpenAiCompatibleConnectionSettings { BaseUrl = compatible.BaseUrl },
        BedrockProviderSettings bedrock => new BedrockConnectionSettings { Region = bedrock.Region },
        FoundryProviderSettings foundry => new FoundryConnectionSettings { Resource = foundry.Resource },
        VertexProviderSettings vertex => new VertexConnectionSettings { ProjectId = vertex.ProjectId, Location = vertex.Location },
        _ => throw new ArgumentOutOfRangeException(nameof(settings))
    };

    public static AiProviderCredential Credential(AiProviderCredentialInput credential) => credential switch
    {
        AiApiKeyCredentialInput key => new AiProviderApiKey { Key = key.Key },
        AiAwsAccessKeyCredentialInput key => new AiProviderAwsAccessKey { AccessKeyId = key.AccessKeyId, SecretAccessKey = key.SecretAccessKey },
        AiAzureServicePrincipalCredentialInput principal => new AiProviderAzureServicePrincipal
        {
            TenantId = principal.TenantId, ClientId = principal.ClientId, ClientSecret = principal.ClientSecret
        },
        AiGoogleServiceAccountKeyCredentialInput key => new AiProviderGoogleServiceAccountKey
        {
            ClientEmail = key.ClientEmail, PrivateKeyId = key.PrivateKeyId, PrivateKey = key.PrivateKey
        },
        _ => throw new ArgumentOutOfRangeException(nameof(credential))
    };

    public static AiProviderProtocolKind Protocol(AiProviderProtocol protocol) => (AiProviderProtocolKind)protocol;
    public static AiProviderProtocol Protocol(AiProviderProtocolKind protocol) => (AiProviderProtocol)protocol;
    public static AiProviderCredentialType CredentialType(AiProviderCredentialKind kind) => (AiProviderCredentialType)kind;
}
