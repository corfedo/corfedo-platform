using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MessagePack;

namespace Corfedo.Contracts.Ai;

/// <summary>The service hosting a connection's models; <see cref="AiProviderConnectionSettings"/> has one record per service.</summary>
public enum AiProviderType { Anthropic = 0, OpenAi = 1, DeepSeek = 2, OpenRouter = 3, OpenAiCompatible = 4, Bedrock = 5, Foundry = 6, Gemini = 7, Vertex = 8 }

/// <summary>The API a connection's model calls use.</summary>
public enum AiProviderProtocol { AnthropicMessages = 0, OpenAiResponses = 1, ChatCompletions = 2, Gemini = 3 }

/// <summary>How a connection authenticates; <see cref="AiProviderCredentialInput"/> has one record per type.</summary>
public enum AiProviderCredentialType { ApiKey = 0, AwsAccessKey = 1, AzureServicePrincipal = 2, GoogleServiceAccountKey = 3 }

/// <summary>Where a connection's calls go, typed per service; the record names the service.</summary>
[Union(0, typeof(AnthropicConnectionSettings))]
[Union(1, typeof(OpenAiConnectionSettings))]
[Union(2, typeof(DeepSeekConnectionSettings))]
[Union(3, typeof(OpenRouterConnectionSettings))]
[Union(4, typeof(OpenAiCompatibleConnectionSettings))]
[Union(5, typeof(BedrockConnectionSettings))]
[Union(6, typeof(FoundryConnectionSettings))]
[Union(7, typeof(GeminiConnectionSettings))]
[Union(8, typeof(VertexConnectionSettings))]
public abstract record AiProviderConnectionSettings
{
    [IgnoreMember] public abstract AiProviderType Kind { get; }
    public virtual void Validate() { }
}

[MessagePackObject] public sealed record AnthropicConnectionSettings : AiProviderConnectionSettings { [IgnoreMember] public override AiProviderType Kind => AiProviderType.Anthropic; }
[MessagePackObject] public sealed record OpenAiConnectionSettings : AiProviderConnectionSettings { [IgnoreMember] public override AiProviderType Kind => AiProviderType.OpenAi; }
[MessagePackObject] public sealed record DeepSeekConnectionSettings : AiProviderConnectionSettings { [IgnoreMember] public override AiProviderType Kind => AiProviderType.DeepSeek; }
[MessagePackObject] public sealed record OpenRouterConnectionSettings : AiProviderConnectionSettings { [IgnoreMember] public override AiProviderType Kind => AiProviderType.OpenRouter; }
[MessagePackObject] public sealed record GeminiConnectionSettings : AiProviderConnectionSettings { [IgnoreMember] public override AiProviderType Kind => AiProviderType.Gemini; }

/// <summary>
/// An OpenAI-compatible endpoint: an HTTP or HTTPS base URL without credentials, query or fragment. The deployment's egress mode decides which
/// schemes and hosts it may name.
/// </summary>
[MessagePackObject]
public sealed record OpenAiCompatibleConnectionSettings : AiProviderConnectionSettings
{
    [IgnoreMember] public override AiProviderType Kind => AiProviderType.OpenAiCompatible;
    [Key(0)] public required string BaseUrl { get; init; }

    public override void Validate()
    {
        if (BaseUrl is not { Length: <= 2048 } || !Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "An OpenAI-compatible provider requires an HTTP(S) base URL without credentials, query or fragment.");
    }
}

/// <summary>
/// An Amazon Bedrock connection: an AWS Region of the commercial or GovCloud (US) partition, such as <c>us-east-1</c>. Its endpoints are
/// derived from the Region.
/// </summary>
[MessagePackObject]
public sealed partial record BedrockConnectionSettings : AiProviderConnectionSettings
{
    [IgnoreMember] public override AiProviderType Kind => AiProviderType.Bedrock;
    [Key(0)] public required string Region { get; init; }

    public override void Validate()
    {
        if (Region is null || !RegionPattern().IsMatch(Region) || Region.StartsWith("cn-", StringComparison.Ordinal))
            throw new OperationFailure(FailureCode.InvalidArgument, "Amazon Bedrock requires an AWS Region such as us-east-1.");
    }

    [GeneratedRegex("^[a-z]{2}(-gov)?-[a-z]+-[0-9]{1,2}$")]
    private static partial Regex RegionPattern();
}

/// <summary>
/// A Microsoft Foundry or Azure OpenAI connection: the resource's name, its custom subdomain in the Azure public cloud, such as
/// <c>contoso-ai</c>. Its endpoints are derived from the name.
/// </summary>
[MessagePackObject]
public sealed partial record FoundryConnectionSettings : AiProviderConnectionSettings
{
    [IgnoreMember] public override AiProviderType Kind => AiProviderType.Foundry;
    [Key(0)] public required string Resource { get; init; }

    public override void Validate()
    {
        if (Resource is null || !ResourcePattern().IsMatch(Resource))
            throw new OperationFailure(FailureCode.InvalidArgument,
                "Microsoft Foundry requires the resource name: 2–64 lowercase letters, digits and hyphens, starting and ending with a letter or digit.");
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}[a-z0-9]$")]
    private static partial Regex ResourcePattern();
}

/// <summary>
/// A Google Vertex AI connection: the Google Cloud project ID, such as <c>my-project</c>, and the location, a region such as
/// <c>us-central1</c> or <c>global</c>. Its endpoints are derived from both.
/// </summary>
[MessagePackObject]
public sealed partial record VertexConnectionSettings : AiProviderConnectionSettings
{
    [IgnoreMember] public override AiProviderType Kind => AiProviderType.Vertex;
    [Key(0)] public required string ProjectId { get; init; }
    [Key(1)] public required string Location { get; init; }

    public override void Validate()
    {
        if (ProjectId is null || !ProjectIdPattern().IsMatch(ProjectId))
            throw new OperationFailure(FailureCode.InvalidArgument,
                "Google Vertex AI requires the project ID: 6–30 lowercase letters, digits and hyphens, starting with a letter and not ending with a hyphen.");
        if (Location is null || !LocationPattern().IsMatch(Location))
            throw new OperationFailure(FailureCode.InvalidArgument, "Google Vertex AI requires a location such as us-central1 or global.");
    }

    [GeneratedRegex("^[a-z][a-z0-9-]{4,28}[a-z0-9]$")]
    private static partial Regex ProjectIdPattern();

    [GeneratedRegex("^(global|[a-z]+-[a-z]+[0-9]{1,2})$")]
    private static partial Regex LocationPattern();
}

/// <summary>A write-only credential of one type; it is never returned.</summary>
[Union(0, typeof(AiApiKeyCredentialInput))]
[Union(1, typeof(AiAwsAccessKeyCredentialInput))]
[Union(2, typeof(AiAzureServicePrincipalCredentialInput))]
[Union(3, typeof(AiGoogleServiceAccountKeyCredentialInput))]
public abstract record AiProviderCredentialInput
{
    [IgnoreMember] public abstract AiProviderCredentialType Type { get; }
    public abstract void Validate();
}

[MessagePackObject]
public sealed record AiApiKeyCredentialInput : AiProviderCredentialInput
{
    [IgnoreMember] public override AiProviderCredentialType Type => AiProviderCredentialType.ApiKey;
    [Key(0)] public required string Key { get; init; }
    public override void Validate() => AiRules.ApiKey(Key);
    public override string ToString() => "AiApiKeyCredentialInput { [redacted] }";
}

/// <summary>An IAM access key: its ID and secret. Temporary credentials with a session token are not accepted.</summary>
[MessagePackObject]
public sealed partial record AiAwsAccessKeyCredentialInput : AiProviderCredentialInput
{
    [IgnoreMember] public override AiProviderCredentialType Type => AiProviderCredentialType.AwsAccessKey;
    [Key(0)] public required string AccessKeyId { get; init; }
    [Key(1)] public required string SecretAccessKey { get; init; }

    public override void Validate()
    {
        if (AccessKeyId is null || !AccessKeyIdPattern().IsMatch(AccessKeyId))
            throw new OperationFailure(FailureCode.InvalidArgument, "An AWS access key ID has 16–128 capital letters and digits.");
        if (SecretAccessKey is not { Length: >= 16 and <= 128 } || SecretAccessKey.Any(c => c is <= ' ' or >= '\u007f'))
            throw new OperationFailure(FailureCode.InvalidArgument, "An AWS secret access key has 16–128 characters without spaces.");
    }

    public override string ToString() => "AiAwsAccessKeyCredentialInput { [redacted] }";

    [GeneratedRegex("^[A-Z0-9]{16,128}$")]
    private static partial Regex AccessKeyIdPattern();
}

/// <summary>A Microsoft Entra application of the Azure public cloud: its directory (tenant) ID, application (client) ID and a client secret.</summary>
[MessagePackObject]
public sealed record AiAzureServicePrincipalCredentialInput : AiProviderCredentialInput
{
    [IgnoreMember] public override AiProviderCredentialType Type => AiProviderCredentialType.AzureServicePrincipal;
    [Key(0)] public required string TenantId { get; init; }
    [Key(1)] public required string ClientId { get; init; }
    [Key(2)] public required string ClientSecret { get; init; }

    public override void Validate()
    {
        if (!Guid.TryParseExact(TenantId, "D", out _))
            throw new OperationFailure(FailureCode.InvalidArgument, "The directory (tenant) ID is a GUID such as 00000000-0000-0000-0000-000000000000.");
        if (!Guid.TryParseExact(ClientId, "D", out _))
            throw new OperationFailure(FailureCode.InvalidArgument, "The application (client) ID is a GUID such as 00000000-0000-0000-0000-000000000000.");
        if (ClientSecret is not { Length: >= 8 and <= 1024 } || ClientSecret.Any(c => c is <= ' ' or >= '\u007f'))
            throw new OperationFailure(FailureCode.InvalidArgument, "A client secret has 8–1024 characters without spaces.");
    }

    public override string ToString() => "AiAzureServicePrincipalCredentialInput { [redacted] }";
}

/// <summary>
/// A Google service account key, from the fields of its JSON key file: <c>client_email</c>, <c>private_key_id</c> and <c>private_key</c>,
/// a PEM-encoded RSA private key.
/// </summary>
[MessagePackObject]
public sealed partial record AiGoogleServiceAccountKeyCredentialInput : AiProviderCredentialInput
{
    [IgnoreMember] public override AiProviderCredentialType Type => AiProviderCredentialType.GoogleServiceAccountKey;
    [Key(0)] public required string ClientEmail { get; init; }
    [Key(1)] public required string PrivateKeyId { get; init; }
    [Key(2)] public required string PrivateKey { get; init; }

    public override void Validate()
    {
        if (ClientEmail is null || !ClientEmailPattern().IsMatch(ClientEmail))
            throw new OperationFailure(FailureCode.InvalidArgument, "A service account's email has the form name@project.iam.gserviceaccount.com.");
        if (PrivateKeyId is null || !PrivateKeyIdPattern().IsMatch(PrivateKeyId))
            throw new OperationFailure(FailureCode.InvalidArgument, "A service account key ID has 1–128 letters and digits.");
        if (PrivateKey is not { Length: <= 8192 } || !IsRsaPrivateKey(PrivateKey))
            throw new OperationFailure(FailureCode.InvalidArgument, "A service account key has a PEM-encoded RSA private key.");
    }

    // A PEM public key imports too, so the private parameters are exported to tell them apart.
    private static bool IsRsaPrivateKey(string pem)
    {
        using var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(pem);
            rsa.ExportParameters(includePrivateParameters: true);
        }
        catch (Exception error) when (error is ArgumentException or CryptographicException)
        {
            return false;
        }

        return rsa.KeySize >= 2048;
    }

    public override string ToString() => "AiGoogleServiceAccountKeyCredentialInput { [redacted] }";

    [GeneratedRegex("^[^@\\s]{1,128}@[a-z0-9.-]{1,253}$")]
    private static partial Regex ClientEmailPattern();

    [GeneratedRegex("^[A-Za-z0-9]{1,128}$")]
    private static partial Regex PrivateKeyIdPattern();
}

/// <summary>One context-length tier of a model's prices, per million tokens; it applies from <see cref="FromInputTokens"/> input tokens.</summary>
[MessagePackObject]
public sealed record AiModelPriceTier
{
    [Key(0)] public required long FromInputTokens { get; init; }
    [Key(1)] public required decimal InputPerMillion { get; init; }
    [Key(2)] public required decimal OutputPerMillion { get; init; }
    [Key(3)] public decimal CacheReadPerMillion { get; init; }
    [Key(4)] public decimal CacheWritePerMillion { get; init; }
    [Key(5)] public decimal ReasoningPerMillion { get; init; }
}

/// <summary>The price schedule of one model: tiers ordered by their input threshold, the first starting at zero.</summary>
[MessagePackObject]
public sealed record AiModelPrices
{
    [Key(0)] public required string Model { get; init; }
    [Key(1)] public required IReadOnlyList<AiModelPriceTier> Tiers { get; init; }
}

/// <summary>
/// The limits an administrator entered for one model: its context window, its longest reply in tokens, and whether the provider constrains
/// replies to a JSON Schema for it.
/// </summary>
[MessagePackObject]
public sealed record AiModelLimits
{
    public const int MinimumContextWindow = 1_000, MaximumContextWindow = 10_000_000, MaximumOutputTokensLimit = 1_000_000;

    [Key(0)] public required string Model { get; init; }
    [Key(1)] public required int ContextWindow { get; init; }
    [Key(2)] public required int MaximumOutputTokens { get; init; }
    [Key(3)] public bool StructuredOutput { get; init; }
}

/// <summary>Why a provider test failed: the credential was rejected, the endpoint did not answer, the egress mode blocked it, the provider limited the rate, or it answered unexpectedly.</summary>
public enum AiProviderTestFailure { RejectedCredential = 0, Unreachable = 1, Blocked = 2, RateLimited = 3, UnexpectedResponse = 4 }

/// <summary>A test of the connection's current settings and credential; <see cref="Failure"/> is null when it succeeded.</summary>
[MessagePackObject]
public sealed record AiProviderTest
{
    [Key(0)] public required DateTimeOffset TestedAt { get; init; }
    [Key(1)] public AiProviderTestFailure? Failure { get; init; }
}

/// <summary>
/// A provider connection. <see cref="Models"/> are the model IDs its last successful test listed at <see cref="ModelsListedAt"/>; they are
/// advisory, and <see cref="ModelsTruncated"/> means the provider listed more. <see cref="Limits"/> are the entered model limits.
/// </summary>
[MessagePackObject]
public sealed record AiProviderConnectionView
{
    [Key(0)] public required Guid ProviderConnectionId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required AiProviderConnectionSettings Settings { get; init; }
    [Key(3)] public required AiProviderProtocol Protocol { get; init; }
    [Key(4)] public required bool Enabled { get; init; }
    [Key(5)] public required long Revision { get; init; }
    [Key(6)] public required IReadOnlyList<AiModelPrices> Prices { get; init; }
    [Key(7)] public AiProviderTest? LastTest { get; init; }
    [Key(8)] public IReadOnlyList<string> Models { get; init; } = [];
    [Key(9)] public DateTimeOffset? ModelsListedAt { get; init; }
    [Key(10)] public bool ModelsTruncated { get; init; }
    [Key(11)] public IReadOnlyList<AiModelLimits> Limits { get; init; } = [];
    [Key(12)] public required AiProviderCredentialType CredentialType { get; init; }
    [IgnoreMember] public AiProviderType Kind => Settings.Kind;
}

[Operation("ai.providers.list", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record ListAiProvidersRequest : IOperation<ListAiProvidersResponse>;

[MessagePackObject]
public sealed record ListAiProvidersResponse
{
    [Key(0)] public required IReadOnlyList<AiProviderConnectionView> Providers { get; init; }
}

/// <summary>
/// Creates a provider connection of the settings' service. The protocol may be omitted when the service has one. The credential is stored as
/// an encrypted tenant secret and never returned.
/// </summary>
[Operation("ai.providers.create", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record CreateAiProviderRequest : IOperation<CreateAiProviderResponse>
{
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public required AiProviderConnectionSettings Settings { get; init; }
    [Key(2)] public AiProviderProtocol? Protocol { get; init; }
    [Key(3)] public required AiProviderCredentialInput Credential { get; init; }

    public void Validate()
    {
        AiRules.Name(Name);
        if (Settings is null || Credential is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "Settings and a credential are required.");
        if (Protocol is { } protocol && !Enum.IsDefined(protocol))
            throw new OperationFailure(FailureCode.InvalidArgument, "Unknown protocol.");
        Settings.Validate();
        Credential.Validate();
    }

    public override string ToString() => nameof(CreateAiProviderRequest);
}

[MessagePackObject]
public sealed record CreateAiProviderResponse
{
    [Key(0)] public required AiProviderConnectionView Provider { get; init; }
}

/// <summary>
/// Renames, enables or disables a provider connection, and replaces its settings or credential when they are set. New settings require a new
/// credential, so a credential is only sent where it was entered for.
/// </summary>
[Operation("ai.providers.change", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record ChangeAiProviderRequest : IOperation<ChangeAiProviderResponse>
{
    [Key(0)] public required Guid ProviderConnectionId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public AiProviderConnectionSettings? Settings { get; init; }
    [Key(3)] public AiProviderCredentialInput? Credential { get; init; }
    [Key(4)] public required bool Enabled { get; init; }
    [Key(5)] public required long ExpectedRevision { get; init; }

    public void Validate()
    {
        AiRules.Name(Name);
        if (ProviderConnectionId == Guid.Empty || ExpectedRevision < 1)
            throw new OperationFailure(FailureCode.InvalidArgument, "A provider connection and its expected revision are required.");
        Settings?.Validate();
        Credential?.Validate();
    }

    public override string ToString() => nameof(ChangeAiProviderRequest);
}

[MessagePackObject]
public sealed record ChangeAiProviderResponse
{
    [Key(0)] public required AiProviderConnectionView Provider { get; init; }
}

/// <summary>
/// Lists the provider's models with the stored credential, without spending tokens, and records the outcome. A change of the connection while it
/// is tested discards the result.
/// </summary>
[Operation("ai.providers.test", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record TestAiProviderRequest : IOperation<TestAiProviderResponse>
{
    [Key(0)] public required Guid ProviderConnectionId { get; init; }

    public void Validate()
    {
        if (ProviderConnectionId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A provider connection is required.");
    }
}

[MessagePackObject]
public sealed record TestAiProviderResponse
{
    [Key(0)] public required AiProviderConnectionView Provider { get; init; }
}

/// <summary>
/// Deletes a provider connection and its credential, prices and model limits. Refused while the current version of a profile or an unfinished run uses it; runs
/// that used it keep their record.
/// </summary>
[Operation("ai.providers.delete", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record DeleteAiProviderRequest : IOperation<DeleteAiProviderResponse>
{
    [Key(0)] public required Guid ProviderConnectionId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }

    public void Validate()
    {
        if (ProviderConnectionId == Guid.Empty || ExpectedRevision < 1)
            throw new OperationFailure(FailureCode.InvalidArgument, "A provider connection and its expected revision are required.");
    }
}

[MessagePackObject]
public sealed record DeleteAiProviderResponse
{
    [Key(0)] public required Guid ProviderConnectionId { get; init; }
}

/// <summary>Replaces a provider connection's price schedules.</summary>
[Operation("ai.providers.prices.set", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record SetAiProviderPricesRequest : IOperation<SetAiProviderPricesResponse>
{
    public const int MaximumModels = 100, MaximumTiers = 4;

    [Key(0)] public required Guid ProviderConnectionId { get; init; }
    [Key(1)] public required IReadOnlyList<AiModelPrices> Prices { get; init; }
    [Key(2)] public required long ExpectedRevision { get; init; }

    public void Validate()
    {
        if (ProviderConnectionId == Guid.Empty || ExpectedRevision < 1 || Prices is null || Prices.Count > MaximumModels)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A provider connection, its expected revision and at most {MaximumModels} model schedules are required.");
        foreach (var model in Prices)
        {
            if (model?.Tiers is null || model.Tiers.Count is < 1 or > MaximumTiers || model.Tiers[0]?.FromInputTokens != 0
                || model.Tiers.Any(tier => tier is null || !AiRules.IsRate(tier.InputPerMillion) || !AiRules.IsRate(tier.OutputPerMillion)
                    || !AiRules.IsRate(tier.CacheReadPerMillion) || !AiRules.IsRate(tier.CacheWritePerMillion) || !AiRules.IsRate(tier.ReasoningPerMillion))
                || model.Tiers.Zip(model.Tiers.Skip(1)).Any(pair => pair.Second.FromInputTokens <= pair.First.FromInputTokens))
                throw new OperationFailure(FailureCode.InvalidArgument,
                    $"Each model has 1–{MaximumTiers} tiers with non-negative rates, the first from zero input tokens and later ones ascending.");
            AiRules.Model(model.Model);
        }

        if (Prices.Select(x => x.Model).Distinct(StringComparer.Ordinal).Count() != Prices.Count)
            throw new OperationFailure(FailureCode.InvalidArgument, "Each model has one price schedule.");
    }
}

[MessagePackObject]
public sealed record SetAiProviderPricesResponse
{
    [Key(0)] public required AiProviderConnectionView Provider { get; init; }
}

/// <summary>Replaces a provider connection's model limits; a model without limits runs with conservative defaults.</summary>
[Operation("ai.providers.limits.set", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.AiManage)]
[MessagePackObject]
public sealed record SetAiProviderModelLimitsRequest : IOperation<SetAiProviderModelLimitsResponse>
{
    public const int MaximumModels = 100;

    [Key(0)] public required Guid ProviderConnectionId { get; init; }
    [Key(1)] public required IReadOnlyList<AiModelLimits> Limits { get; init; }
    [Key(2)] public required long ExpectedRevision { get; init; }

    public void Validate()
    {
        if (ProviderConnectionId == Guid.Empty || ExpectedRevision < 1 || Limits is null || Limits.Count > MaximumModels)
            throw new OperationFailure(FailureCode.InvalidArgument, $"A provider connection, its expected revision and limits of at most {MaximumModels} models are required.");
        foreach (var model in Limits)
        {
            if (model is null || model.ContextWindow is < AiModelLimits.MinimumContextWindow or > AiModelLimits.MaximumContextWindow
                || model.MaximumOutputTokens is < 1 or > AiModelLimits.MaximumOutputTokensLimit || model.MaximumOutputTokens >= model.ContextWindow)
                throw new OperationFailure(FailureCode.InvalidArgument,
                    "Each model has a context window of 1,000–10,000,000 tokens and replies of 1–1,000,000 tokens, shorter than its context window.");
            AiRules.Model(model.Model);
        }

        if (Limits.Select(x => x.Model).Distinct(StringComparer.Ordinal).Count() != Limits.Count)
            throw new OperationFailure(FailureCode.InvalidArgument, "Each model has one set of limits.");
    }
}

[MessagePackObject]
public sealed record SetAiProviderModelLimitsResponse
{
    [Key(0)] public required AiProviderConnectionView Provider { get; init; }
}
