using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of the workspace's AI provider connections, profiles and spending limits. Credentials are accepted and never returned.
// Revisions are decimal strings; amounts and rates are US dollars.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAiProviderKind>))]
public enum BrowserAiProviderKind { Anthropic, OpenAi, DeepSeek, OpenRouter, OpenAiCompatible, Bedrock, Foundry, Gemini, Vertex }

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAiProviderProtocol>))]
public enum BrowserAiProviderProtocol { AnthropicMessages, OpenAiResponses, ChatCompletions, Gemini }

/// <summary>How a connection authenticates; each type has its own credential object in <see cref="BrowserAiProviderCredential"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserAiProviderCredentialType>))]
public enum BrowserAiProviderCredentialType { ApiKey, AwsAccessKey, AzureServicePrincipal, GoogleServiceAccountKey }

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAiProviderTestFailure>))]
public enum BrowserAiProviderTestFailure { RejectedCredential, Unreachable, Blocked, RateLimited, UnexpectedResponse }

/// <summary>The settings of a service that takes any, one object per service; services with a fixed endpoint have none.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiProviderSettings
{
    public BrowserAiOpenAiCompatibleSettings? OpenAiCompatible { get; init; }
    public BrowserAiBedrockSettings? Bedrock { get; init; }
    public BrowserAiFoundrySettings? Foundry { get; init; }
    public BrowserAiVertexSettings? Vertex { get; init; }
}

/// <summary>An OpenAI-compatible endpoint's HTTP(S) base URL, without credentials, query or fragment.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiOpenAiCompatibleSettings
{
    public required string BaseUrl { get; init; }
}

/// <summary>An Amazon Bedrock connection's AWS Region, such as us-east-1.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiBedrockSettings
{
    public required string Region { get; init; }
}

/// <summary>A Microsoft Foundry or Azure OpenAI connection's resource name, such as contoso-ai.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiFoundrySettings
{
    public required string Resource { get; init; }
}

/// <summary>A Google Vertex AI connection's project ID and location, such as us-central1 or global.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiVertexSettings
{
    public required string ProjectId { get; init; }
    public required string Location { get; init; }
}

/// <summary>A write-only credential: exactly one object, of a type the service accepts.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiProviderCredential
{
    public BrowserAiApiKeyCredential? ApiKey { get; init; }
    public BrowserAiAwsAccessKeyCredential? AwsAccessKey { get; init; }
    public BrowserAiAzureServicePrincipalCredential? AzureServicePrincipal { get; init; }
    public BrowserAiGoogleServiceAccountKeyCredential? GoogleServiceAccountKey { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiApiKeyCredential
{
    public required string Key { get; init; }
}

/// <summary>An IAM access key; temporary credentials with a session token are not accepted.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiAwsAccessKeyCredential
{
    public required string AccessKeyId { get; init; }
    public required string SecretAccessKey { get; init; }
}

/// <summary>A Microsoft Entra application: its directory (tenant) ID, application (client) ID and a client secret.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiAzureServicePrincipalCredential
{
    public required string TenantId { get; init; }
    public required string ClientId { get; init; }
    public required string ClientSecret { get; init; }
}

/// <summary>A Google service account key: the client_email, private_key_id and private_key fields of its JSON key file.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiGoogleServiceAccountKeyCredential
{
    public required string ClientEmail { get; init; }
    public required string PrivateKeyId { get; init; }
    public required string PrivateKey { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserAiProfileAvailability>))]
public enum BrowserAiProfileAvailability { AllMembers, Groups }

/// <summary>One context-length tier of a model's prices per million tokens, applying from <see cref="FromInputTokens"/> input tokens.</summary>
public sealed record BrowserAiModelPriceTier
{
    public required long FromInputTokens { get; init; }
    public required decimal InputPerMillion { get; init; }
    public required decimal OutputPerMillion { get; init; }
    public decimal CacheReadPerMillion { get; init; }
    public decimal CacheWritePerMillion { get; init; }
    public decimal ReasoningPerMillion { get; init; }
}

public sealed record BrowserAiModelPrices
{
    public required string Model { get; init; }
    public required IReadOnlyList<BrowserAiModelPriceTier> Tiers { get; init; }
}

/// <summary>
/// The limits entered for one model: its context window and longest reply in tokens, and whether the provider constrains replies to a JSON
/// Schema for it.
/// </summary>
public sealed record BrowserAiModelLimits
{
    public required string Model { get; init; }
    public required int ContextWindow { get; init; }
    public required int MaximumOutputTokens { get; init; }
    public bool StructuredOutput { get; init; }
}

/// <summary>A test of the connection's current settings and credential; no failure means it succeeded.</summary>
public sealed record BrowserAiProviderTest
{
    public required DateTimeOffset TestedAt { get; init; }
    public BrowserAiProviderTestFailure? Failure { get; init; }
}

/// <summary>
/// A provider connection. Models are the IDs its last successful test listed (advisory); truncated means the provider listed more. Without
/// a test since the settings or credential changed, there is no last test and no model list. A model without limits runs with a context window of
/// 128,000 tokens, replies of up to 8,192 tokens and no constrained JSON.
/// </summary>
public sealed record BrowserAiProvider
{
    public required Guid ProviderConnectionId { get; init; }
    public required string Name { get; init; }
    public required BrowserAiProviderKind Kind { get; init; }
    public required BrowserAiProviderProtocol Protocol { get; init; }
    public required BrowserAiProviderSettings Settings { get; init; }
    public required BrowserAiProviderCredentialType CredentialType { get; init; }
    public required bool Enabled { get; init; }
    public required string Revision { get; init; }
    public required IReadOnlyList<BrowserAiModelPrices> Prices { get; init; }
    public BrowserAiProviderTest? LastTest { get; init; }
    public required IReadOnlyList<string> Models { get; init; }
    public DateTimeOffset? ModelsListedAt { get; init; }
    public required bool ModelsTruncated { get; init; }
    public required IReadOnlyList<BrowserAiModelLimits> Limits { get; init; }
}

public sealed record BrowserAiProviders
{
    public required IReadOnlyList<BrowserAiProvider> Providers { get; init; }
}

/// <summary>
/// Creates a provider connection. Settings are required for a service that takes them; the protocol may be omitted when the service has one.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiProviderCreate
{
    public required string Name { get; init; }
    public required BrowserAiProviderKind Kind { get; init; }
    public BrowserAiProviderProtocol? Protocol { get; init; }
    public BrowserAiProviderSettings? Settings { get; init; }
    public required BrowserAiProviderCredential Credential { get; init; }
}

/// <summary>
/// Renames, enables or disables a provider connection. Settings replace the stored ones and require a credential; a credential replaces the
/// stored one.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiProviderChange
{
    public required string Name { get; init; }
    public BrowserAiProviderSettings? Settings { get; init; }
    public BrowserAiProviderCredential? Credential { get; init; }
    public required bool Enabled { get; init; }
    public required string ExpectedRevision { get; init; }
}

/// <summary>Replaces every price schedule of a provider connection.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiProviderPrices
{
    public required IReadOnlyList<BrowserAiModelPrices> Prices { get; init; }
    public required string ExpectedRevision { get; init; }
}

/// <summary>Replaces every model's limits on a provider connection.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiProviderModelLimits
{
    public required IReadOnlyList<BrowserAiModelLimits> Limits { get; init; }
    public required string ExpectedRevision { get; init; }
}

/// <summary>
/// A profile version's settings. Tools are core tool names (search_code, read_file, list_tree, delegate). Omitted budgets take their
/// defaults; a cost cap bounds each run's spend.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiProfileSettings
{
    public string Description { get; init; } = "";
    public required Guid ProviderConnectionId { get; init; }
    public required string Model { get; init; }
    public string? SubagentModel { get; init; }
    public string? Instructions { get; init; }
    public required IReadOnlyList<string> Tools { get; init; }
    public int? ModelCallBudget { get; init; }
    public int? ToolCallsPerResponse { get; init; }
    public int? ScriptCallsPerRun { get; init; }
    public int? OutputTokensPerCall { get; init; }
    public int? RunDeadlineSeconds { get; init; }
    public int? MaximumSubagentDepth { get; init; }
    public int? MaximumSubagentFanOut { get; init; }
    public int? ContextThresholdPercent { get; init; }
    public decimal? CostCap { get; init; }
}

/// <summary>Creates a profile; without an availability it is available to every member.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiProfileCreate
{
    public required string Name { get; init; }
    public BrowserAiProfileAvailability Availability { get; init; } = BrowserAiProfileAvailability.AllMembers;
    public IReadOnlyList<Guid> GroupIds { get; init; } = [];
    public required BrowserAiProfileSettings Settings { get; init; }
}

/// <summary>
/// Saves a profile: a changed name or changed settings publish the next version (runs already started keep theirs), and a changed
/// availability applies with them.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiProfileUpdate
{
    public required string Name { get; init; }
    public required BrowserAiProfileSettings Settings { get; init; }
    public required BrowserAiProfileAvailability Availability { get; init; }
    public IReadOnlyList<Guid> GroupIds { get; init; } = [];
    public required string ExpectedRevision { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiExpectedRevision
{
    public required string ExpectedRevision { get; init; }
}

/// <summary>A profile as administrators manage it: its availability and its current version's settings with every budget.</summary>
public sealed record BrowserAiManagedProfile
{
    public required Guid ProfileId { get; init; }
    public required string Name { get; init; }
    public required BrowserAiProfileAvailability Availability { get; init; }
    /// <summary>The groups whose members may use the profile, in name order.</summary>
    public required IReadOnlyList<BrowserAiProfileGroup> Groups { get; init; }
    public required int Version { get; init; }
    public required string Revision { get; init; }
    public required BrowserAiProfileSettings Settings { get; init; }
    public required bool IsDefault { get; init; }
}

public sealed record BrowserAiProfileGroup
{
    public required Guid GroupId { get; init; }
    public required string Name { get; init; }
}

/// <summary>Every profile, and the revision of the workspace AI settings that a default profile change expects.</summary>
public sealed record BrowserAiManagedProfiles
{
    public required IReadOnlyList<BrowserAiManagedProfile> Profiles { get; init; }
    public required string SettingsRevision { get; init; }
}

/// <summary>Makes a profile the default of new conversations; no profile removes the default.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiDefaultProfileChange
{
    public Guid? ProfileId { get; init; }
    public required string ExpectedRevision { get; init; }
}

/// <summary>Whether Corfedo AI answers over one client channel, and the profile its runs use there.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiClientAgent
{
    public required bool Enabled { get; init; }
    public Guid? ProfileId { get; init; }
}

/// <summary>Corfedo AI over the API and SDKs and over MCP, with the revision of the workspace AI settings.</summary>
public sealed record BrowserAiClientAgents
{
    public required BrowserAiClientAgent Api { get; init; }
    public required BrowserAiClientAgent Mcp { get; init; }
    public required string Revision { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiClientAgentsChange
{
    public required BrowserAiClientAgent Api { get; init; }
    public required BrowserAiClientAgent Mcp { get; init; }
    public required string ExpectedRevision { get; init; }
}

/// <summary>Which client channels Corfedo AI answers on.</summary>
public sealed record BrowserAiClientAgentStatus
{
    public required bool Api { get; init; }
    public required bool Mcp { get; init; }
}

/// <summary>The tenant's monthly limit, the default monthly limit of each member and the tenant's spend this UTC month; a null limit is no limit.</summary>
public sealed record BrowserAiLimits
{
    public decimal? TenantMonthlyLimit { get; init; }
    public decimal? ActorMonthlyLimit { get; init; }
    public required string Revision { get; init; }
    public required DateTimeOffset MonthStart { get; init; }
    public required DateTimeOffset ResetsAt { get; init; }
    public required decimal TenantSpend { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiLimitsChange
{
    public decimal? TenantMonthlyLimit { get; init; }
    public decimal? ActorMonthlyLimit { get; init; }
    /// <summary>The revision read with the limits; "0" while the workspace has the defaults.</summary>
    public required string ExpectedRevision { get; init; }
}

/// <summary>A member's or service account's own monthly limit, replacing the default, with the name in the workspace directory.</summary>
public sealed record BrowserAiActorLimit
{
    public required Guid ActorId { get; init; }
    public required decimal MonthlyLimit { get; init; }
    public string? DisplayName { get; init; }
    public required bool ServiceAccount { get; init; }
}

public sealed record BrowserAiActorLimits
{
    public required IReadOnlyList<BrowserAiActorLimit> Overrides { get; init; }
    public string? NextCursor { get; init; }
}

/// <summary>Sets an actor's monthly limit; a null limit removes the override, so the default applies again.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAiActorLimitChange
{
    public decimal? MonthlyLimit { get; init; }
}

public sealed record BrowserAiActorLimitResult
{
    public required Guid ActorId { get; init; }
    public decimal? MonthlyLimit { get; init; }
}
