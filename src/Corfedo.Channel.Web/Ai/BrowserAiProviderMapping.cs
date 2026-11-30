using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;

namespace Corfedo.Channel.Web;

/// <summary>Maps browser provider settings and credentials, one object per service or credential type, to the contract records.</summary>
internal static class BrowserAiProviderMapping
{
    /// <summary>The settings of a new connection of the service: the service's own object, or none for a service with a fixed endpoint.</summary>
    public static AiProviderConnectionSettings Settings(BrowserAiProviderKind kind, BrowserAiProviderSettings? settings) => (kind, Settings(settings)) switch
    {
        (BrowserAiProviderKind.OpenAiCompatible, OpenAiCompatibleConnectionSettings compatible) => compatible,
        (BrowserAiProviderKind.OpenAiCompatible, _) => throw new OperationFailure(FailureCode.InvalidArgument, "An OpenAI-compatible provider requires a base URL."),
        (BrowserAiProviderKind.Bedrock, BedrockConnectionSettings bedrock) => bedrock,
        (BrowserAiProviderKind.Bedrock, _) => throw new OperationFailure(FailureCode.InvalidArgument, "Amazon Bedrock requires an AWS Region."),
        (BrowserAiProviderKind.Foundry, FoundryConnectionSettings foundry) => foundry,
        (BrowserAiProviderKind.Foundry, _) => throw new OperationFailure(FailureCode.InvalidArgument, "Microsoft Foundry requires the resource name."),
        (BrowserAiProviderKind.Vertex, VertexConnectionSettings vertex) => vertex,
        (BrowserAiProviderKind.Vertex, _) => throw new OperationFailure(FailureCode.InvalidArgument, "Google Vertex AI requires the project ID and location."),
        (_, not null) => throw new OperationFailure(FailureCode.InvalidArgument, "This provider takes no settings."),
        (BrowserAiProviderKind.Anthropic, null) => new AnthropicConnectionSettings(),
        (BrowserAiProviderKind.OpenAi, null) => new OpenAiConnectionSettings(),
        (BrowserAiProviderKind.DeepSeek, null) => new DeepSeekConnectionSettings(),
        (BrowserAiProviderKind.OpenRouter, null) => new OpenRouterConnectionSettings(),
        (BrowserAiProviderKind.Gemini, null) => new GeminiConnectionSettings(),
        _ => throw new OperationFailure(FailureCode.InvalidArgument, "Unknown provider kind.")
    };

    /// <summary>Replacement settings, or null to keep the stored ones; at most one service's object is set.</summary>
    public static AiProviderConnectionSettings? Settings(BrowserAiProviderSettings? settings)
    {
        if (settings is null) return null;
        AiProviderConnectionSettings?[] given =
        [
            settings.OpenAiCompatible is { } compatible ? new OpenAiCompatibleConnectionSettings { BaseUrl = compatible.BaseUrl } : null,
            settings.Bedrock is { } bedrock ? new BedrockConnectionSettings { Region = bedrock.Region } : null,
            settings.Foundry is { } foundry ? new FoundryConnectionSettings { Resource = foundry.Resource } : null,
            settings.Vertex is { } vertex ? new VertexConnectionSettings { ProjectId = vertex.ProjectId, Location = vertex.Location } : null
        ];
        return given.Count(x => x is not null) <= 1 ? given.SingleOrDefault(x => x is not null)
            : throw new OperationFailure(FailureCode.InvalidArgument, "At most one settings object is allowed.");
    }

    public static BrowserAiProviderSettings Settings(AiProviderConnectionSettings settings) => new()
    {
        OpenAiCompatible = settings is OpenAiCompatibleConnectionSettings compatible ? new() { BaseUrl = compatible.BaseUrl } : null,
        Bedrock = settings is BedrockConnectionSettings bedrock ? new() { Region = bedrock.Region } : null,
        Foundry = settings is FoundryConnectionSettings foundry ? new() { Resource = foundry.Resource } : null,
        Vertex = settings is VertexConnectionSettings vertex ? new() { ProjectId = vertex.ProjectId, Location = vertex.Location } : null
    };

    /// <summary>The credential, or null when none is given; exactly one credential object is set.</summary>
    public static AiProviderCredentialInput? Credential(BrowserAiProviderCredential? credential)
    {
        if (credential is null) return null;
        AiProviderCredentialInput?[] given =
        [
            credential.ApiKey is { } key ? new AiApiKeyCredentialInput { Key = key.Key } : null,
            credential.AwsAccessKey is { } access ? new AiAwsAccessKeyCredentialInput { AccessKeyId = access.AccessKeyId, SecretAccessKey = access.SecretAccessKey } : null,
            credential.AzureServicePrincipal is { } principal ? new AiAzureServicePrincipalCredentialInput
            {
                TenantId = principal.TenantId, ClientId = principal.ClientId, ClientSecret = principal.ClientSecret
            } : null,
            credential.GoogleServiceAccountKey is { } account ? new AiGoogleServiceAccountKeyCredentialInput
            {
                ClientEmail = account.ClientEmail, PrivateKeyId = account.PrivateKeyId, PrivateKey = account.PrivateKey
            } : null
        ];
        return given.Count(x => x is not null) == 1 ? given.Single(x => x is not null)
            : throw new OperationFailure(FailureCode.InvalidArgument, "Exactly one credential object is required.");
    }
}
