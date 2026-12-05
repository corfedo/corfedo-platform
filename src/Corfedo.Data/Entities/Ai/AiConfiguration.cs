using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Corfedo.Data.Entities.Ai;

/// <summary>The service hosting a connection's models. Each service has one settings record.</summary>
public enum AiProviderKind { Anthropic = 0, OpenAi = 1, DeepSeek = 2, OpenRouter = 3, OpenAiCompatible = 4, Bedrock = 5, Foundry = 6, Gemini = 7, Vertex = 8 }

/// <summary>The API a connection's model calls use.</summary>
public enum AiProviderProtocolKind { AnthropicMessages = 0, OpenAiResponses = 1, ChatCompletions = 2, Gemini = 3 }

/// <summary>How a connection authenticates; the secret envelope purpose names the kind.</summary>
public enum AiProviderCredentialKind { ApiKey = 0, AwsAccessKey = 1, AzureServicePrincipal = 2, GoogleServiceAccountKey = 3 }

public enum AiProviderTestFailureKind { RejectedCredential = 0, Unreachable = 1, Blocked = 2, RateLimited = 3, UnexpectedResponse = 4 }

/// <summary>
/// Where a connection's calls go, typed per service and stored as JSON with its <c>service</c> discriminator. Services with a fixed endpoint
/// have an empty record.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "service", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(AnthropicProviderSettings), "anthropic")]
[JsonDerivedType(typeof(OpenAiProviderSettings), "openai")]
[JsonDerivedType(typeof(DeepSeekProviderSettings), "deepseek")]
[JsonDerivedType(typeof(OpenRouterProviderSettings), "openrouter")]
[JsonDerivedType(typeof(OpenAiCompatibleProviderSettings), "openai_compatible")]
[JsonDerivedType(typeof(BedrockProviderSettings), "bedrock")]
[JsonDerivedType(typeof(FoundryProviderSettings), "foundry")]
[JsonDerivedType(typeof(GeminiProviderSettings), "gemini")]
[JsonDerivedType(typeof(VertexProviderSettings), "vertex")]
public abstract record AiProviderSettings
{
    [JsonIgnore] public abstract AiProviderKind Kind { get; }

    // jsonb orders keys by length, so the discriminator may follow other properties.
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowOutOfOrderMetadataProperties = true, TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    public static string Serialize(AiProviderSettings settings) => JsonSerializer.Serialize(settings, Options);
    public static AiProviderSettings Deserialize(string json) =>
        JsonSerializer.Deserialize<AiProviderSettings>(json, Options) ?? throw new JsonException("A provider connection requires settings.");

    /// <summary>The settings' type information under the serializer's options; the contract snapshot describes the stored JSON with it.</summary>
    public static JsonTypeInfo TypeInfo => Options.GetTypeInfo(typeof(AiProviderSettings));
}

public sealed record AnthropicProviderSettings : AiProviderSettings { [JsonIgnore] public override AiProviderKind Kind => AiProviderKind.Anthropic; }
public sealed record OpenAiProviderSettings : AiProviderSettings { [JsonIgnore] public override AiProviderKind Kind => AiProviderKind.OpenAi; }
public sealed record DeepSeekProviderSettings : AiProviderSettings { [JsonIgnore] public override AiProviderKind Kind => AiProviderKind.DeepSeek; }
public sealed record OpenRouterProviderSettings : AiProviderSettings { [JsonIgnore] public override AiProviderKind Kind => AiProviderKind.OpenRouter; }
public sealed record GeminiProviderSettings : AiProviderSettings { [JsonIgnore] public override AiProviderKind Kind => AiProviderKind.Gemini; }

public sealed record OpenAiCompatibleProviderSettings : AiProviderSettings
{
    [JsonIgnore] public override AiProviderKind Kind => AiProviderKind.OpenAiCompatible;
    public required string BaseUrl { get; init; }
}

/// <summary>An Amazon Bedrock connection: the AWS Region its endpoints are in.</summary>
public sealed record BedrockProviderSettings : AiProviderSettings
{
    [JsonIgnore] public override AiProviderKind Kind => AiProviderKind.Bedrock;
    public required string Region { get; init; }
}

/// <summary>A Microsoft Foundry or Azure OpenAI connection: the Azure resource (its custom subdomain) its endpoints are derived from.</summary>
public sealed record FoundryProviderSettings : AiProviderSettings
{
    [JsonIgnore] public override AiProviderKind Kind => AiProviderKind.Foundry;
    public required string Resource { get; init; }
}

/// <summary>A Google Vertex AI connection: the Google Cloud project and the location (a region or <c>global</c>) its calls go to.</summary>
public sealed record VertexProviderSettings : AiProviderSettings
{
    [JsonIgnore] public override AiProviderKind Kind => AiProviderKind.Vertex;
    public required string ProjectId { get; init; }
    public required string Location { get; init; }
}

/// <summary>
/// The stored form of a connection's credential, typed per credential kind: the JSON inside its secret envelope, with its <c>kind</c>
/// discriminator.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(AiProviderApiKey), "api_key")]
[JsonDerivedType(typeof(AiProviderAwsAccessKey), "aws_access_key")]
[JsonDerivedType(typeof(AiProviderAzureServicePrincipal), "azure_service_principal")]
[JsonDerivedType(typeof(AiProviderGoogleServiceAccountKey), "google_service_account_key")]
public abstract record AiProviderCredential
{
    [JsonIgnore] public abstract AiProviderCredentialKind Kind { get; }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>The envelope purpose binds each stored credential to its kind.</summary>
    public static string SecretPurpose(AiProviderCredentialKind kind) => kind switch
    {
        AiProviderCredentialKind.ApiKey => "ai.provider.api-key",
        AiProviderCredentialKind.AwsAccessKey => "ai.provider.aws-access-key",
        AiProviderCredentialKind.AzureServicePrincipal => "ai.provider.azure-service-principal",
        AiProviderCredentialKind.GoogleServiceAccountKey => "ai.provider.google-service-account-key",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static byte[] Serialize(AiProviderCredential credential) => JsonSerializer.SerializeToUtf8Bytes(credential, Options);
    public static AiProviderCredential Deserialize(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize<AiProviderCredential>(json, Options) ?? throw new JsonException("A provider credential is required.");
}

public sealed record AiProviderApiKey : AiProviderCredential
{
    [JsonIgnore] public override AiProviderCredentialKind Kind => AiProviderCredentialKind.ApiKey;
    public required string Key { get; init; }
    public override string ToString() => "AiProviderApiKey { [redacted] }";
}

/// <summary>An IAM access key whose requests are signed with AWS Signature Version 4.</summary>
public sealed record AiProviderAwsAccessKey : AiProviderCredential
{
    [JsonIgnore] public override AiProviderCredentialKind Kind => AiProviderCredentialKind.AwsAccessKey;
    public required string AccessKeyId { get; init; }
    public required string SecretAccessKey { get; init; }
    public override string ToString() => "AiProviderAwsAccessKey { [redacted] }";
}

/// <summary>A Microsoft Entra application's client secret, exchanged for access tokens through the client credentials grant.</summary>
public sealed record AiProviderAzureServicePrincipal : AiProviderCredential
{
    [JsonIgnore] public override AiProviderCredentialKind Kind => AiProviderCredentialKind.AzureServicePrincipal;
    public required string TenantId { get; init; }
    public required string ClientId { get; init; }
    public required string ClientSecret { get; init; }
    public override string ToString() => "AiProviderAzureServicePrincipal { [redacted] }";
}

/// <summary>A Google service account key: the account's email, the key's ID and its PEM-encoded RSA private key, which signs token requests.</summary>
public sealed record AiProviderGoogleServiceAccountKey : AiProviderCredential
{
    [JsonIgnore] public override AiProviderCredentialKind Kind => AiProviderCredentialKind.GoogleServiceAccountKey;
    public required string ClientEmail { get; init; }
    public required string PrivateKeyId { get; init; }
    public required string PrivateKey { get; init; }
    public override string ToString() => "AiProviderGoogleServiceAccountKey { [redacted] }";
}

/// <summary>
/// A tenant's connection to one model provider. The service is derived from the settings, so a connection cannot hold another service's
/// settings. The credential is a tenant secret envelope of the credential kind. A deleted connection keeps its row, because profile versions
/// and runs reference it, and has no credential.
/// </summary>
public sealed class AiProviderConnection
{
    public Guid ProviderConnectionId { get; set; }
    public Guid TenantId { get; set; }
    public string Name { get; set; } = "";
    public AiProviderKind Kind { get; private set; }
    public AiProviderSettings Settings
    {
        get;
        set { field = value; Kind = value.Kind; }
    } = null!;
    public AiProviderProtocolKind Protocol { get; set; }
    public AiProviderCredentialKind CredentialKind { get; set; }
    public Guid? CredentialRef { get; set; }
    public bool Enabled { get; set; } = true;
    public bool IsDeleted { get; set; }
    public long Revision { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    // The last test of the current settings and credential: when it ran and why it failed, null when it succeeded.
    public DateTimeOffset? LastTestedAt { get; set; }
    public AiProviderTestFailureKind? LastTestFailure { get; set; }
    // The model IDs the last successful test listed; Truncated when the provider listed more than are kept.
    public string[] Models { get; set; } = [];
    public DateTimeOffset? ModelsListedAt { get; set; }
    public bool ModelsTruncated { get; set; }
}

/// <summary>
/// One context-length tier of a model's price schedule on a provider connection: the rates apply to calls whose input reaches
/// <see cref="FromInputTokens"/>. Rates are in US dollars per million tokens.
/// </summary>
public sealed class AiModelPrice
{
    public Guid TenantId { get; set; }
    public Guid ProviderConnectionId { get; set; }
    public string Model { get; set; } = "";
    public long FromInputTokens { get; set; }
    public decimal InputPerMillion { get; set; }
    public decimal OutputPerMillion { get; set; }
    public decimal CacheReadPerMillion { get; set; }
    public decimal CacheWritePerMillion { get; set; }
    public decimal ReasoningPerMillion { get; set; }
}

/// <summary>
/// The limits an administrator entered for one model of a provider connection: its context window, its longest reply, and whether the provider
/// constrains replies to a JSON Schema for it.
/// </summary>
public sealed class AiModelLimit
{
    public Guid TenantId { get; set; }
    public Guid ProviderConnectionId { get; set; }
    public string Model { get; set; } = "";
    public int ContextWindow { get; set; }
    public int MaximumOutputTokens { get; set; }
    public bool StructuredOutput { get; set; }
}

public enum AgentProfileAvailability { AllMembers = 0, Groups = 1 }

/// <summary>A named agent profile. Its settings are immutable versions; runs record the version they started with.</summary>
public sealed class AgentProfile
{
    public Guid ProfileId { get; set; }
    public Guid TenantId { get; set; }
    public string Name { get; set; } = "";
    public AgentProfileAvailability Availability { get; set; }
    public int CurrentVersion { get; set; } = 1;
    public bool IsDeleted { get; set; }
    public long Revision { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class AgentProfileVersion
{
    public Guid TenantId { get; set; }
    public Guid ProfileId { get; set; }
    public int Version { get; set; }
    public string Description { get; set; } = "";
    public Guid ProviderConnectionId { get; set; }
    public string Model { get; set; } = "";
    // The model subagents use; null when they use the main model.
    public string? SubagentModel { get; set; }
    public string? Instructions { get; set; }
    public AgentProfileSettings Settings { get; set; } = new();
    public Guid CreatedByActorId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The tools and budget ceilings of a profile version; a run request may lower the budgets.</summary>
public sealed class AgentProfileSettings
{
    public string[] Tools { get; set; } = [];
    public int ModelCallBudget { get; set; }
    public int ToolCallsPerResponse { get; set; }
    // Tool calls of all run_script calls of a run together.
    public int ScriptCallsPerRun { get; set; }
    public int OutputTokensPerCall { get; set; }
    public int RunDeadlineSeconds { get; set; }
    public int MaximumDepth { get; set; }
    public int MaximumFanOut { get; set; }
    public int ContextThresholdPercent { get; set; }
    public decimal? CostCap { get; set; }
}

/// <summary>A group a profile is available to when its availability is <see cref="AgentProfileAvailability.Groups"/>.</summary>
public sealed class AgentProfileGroup
{
    public Guid TenantId { get; set; }
    public Guid ProfileId { get; set; }
    public Guid GroupId { get; set; }
}

/// <summary>
/// A tenant's AI settings: monthly spending limits, administrator instructions, the default profile of new conversations, Corfedo AI per
/// client channel and the agent trace levels. A tenant without a row has the defaults: no limits, no instructions and the default trace levels.
/// </summary>
public sealed class AiTenantSettings
{
    public Guid TenantId { get; set; }
    public Guid? DefaultProfileId { get; set; }
    public decimal? TenantMonthlyLimit { get; set; }
    // The monthly limit of every actor without an override.
    public decimal? ActorMonthlyLimit { get; set; }
    public string? Instructions { get; set; }
    // Corfedo AI per client channel: off by default, and a channel that is on has the profile its runs use.
    public bool ApiAgentEnabled { get; set; }
    public Guid? ApiAgentProfileId { get; set; }
    public bool McpAgentEnabled { get; set; }
    public Guid? McpAgentProfileId { get; set; }
    // What a member sees of their own runs in conversations they own.
    public AgentTraceLevels OwnRunTraces { get; set; } = AgentTraceLevels.Structure | AgentTraceLevels.Content | AgentTraceLevels.Costs;
    // What holders of AgentTracesRead see of every run, within the installation ceiling; System prompt follows AiManage instead.
    public AgentTraceLevels EveryRunTraces { get; set; }
    public long Revision { get; set; }
}

/// <summary>The detail levels of a run's trace; every other level requires Structure.</summary>
[Flags]
public enum AgentTraceLevels { None = 0, Structure = 1, Content = 2, SystemPrompt = 4, Costs = 8 }

/// <summary>An actor's monthly limit, replacing the tenant's default actor limit in either direction.</summary>
public sealed class AiActorSpendingLimit
{
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public decimal MonthlyLimit { get; set; }
}

/// <summary>Committed spend of a tenant in one UTC calendar month (the first day of the month).</summary>
public sealed class AiTenantMonthlySpend
{
    public Guid TenantId { get; set; }
    public DateOnly Month { get; set; }
    public decimal Amount { get; set; }
}

/// <summary>Committed spend of one actor in a tenant in one UTC calendar month (the first day of the month).</summary>
public sealed class AiActorMonthlySpend
{
    public Guid TenantId { get; set; }
    public Guid ActorId { get; set; }
    public DateOnly Month { get; set; }
    public decimal Amount { get; set; }
}

/// <summary>
/// The greatest revoked revision of a credential whose revocation cancels runs: run starts through it at or below the revision are refused,
/// and its unfinished runs at or below it are cancelled. It only rises; a credential restored after a revocation has a higher revision.
/// </summary>
public sealed class RevokedCredential
{
    public Guid TenantId { get; set; }
    public Guid CredentialReference { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset RevokedAt { get; set; }
}
