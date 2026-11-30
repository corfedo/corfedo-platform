using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Identity;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
[MessagePackObject]
public sealed record ApiKeyPublicKey
{
    [Key(0)] public required string Kty { get; init; }
    [Key(1)] public required string Crv { get; init; }
    [Key(2)] public required string X { get; init; }
    [Key(3)] public required string Y { get; init; }
}

[MessagePackObject]
public sealed record ApiKeyCreated
{
    [Key(0)] public required Guid ClientConnectionId { get; init; }
    [Key(1)] public required string ClientId { get; init; }
    [Key(2)] public required string KeyId { get; init; }
    [Key(3)] public required Guid TenantId { get; init; }
    [Key(4)] public required Guid ActorId { get; init; }
    [Key(5)] public required Uri ApiBaseUri { get; init; }
    [Key(6)] public required string Label { get; init; }
    [Key(7)] public required IReadOnlyList<string> Capabilities { get; init; }
    [Key(8)] public DateTimeOffset? ExpiresAt { get; init; }
    [Key(9)] public required long Revision { get; init; }
    /// <summary>The key's allowed networks in canonical form; null when only the workspace allowlist applies.</summary>
    [Key(10)] public IReadOnlyList<string>? Networks { get; init; }
}

[MessagePackObject]
public sealed record ReplaceApiKeyPublicKeysResponse
{
    [Key(0)] public required Guid ClientConnectionId { get; init; }
    [Key(1)] public required IReadOnlyList<string> KeyIds { get; init; }
    [Key(2)] public required long Revision { get; init; }
}

public static class ApiKeyRules
{
    public static void Validate(string label, IReadOnlyList<string> capabilities, ResourceKindSelection selection)
    {
        if (string.IsNullOrWhiteSpace(label) || label.Length > 100)
            throw new OperationFailure(FailureCode.InvalidArgument, "A key label of 1–100 characters is required.");
        ValidateCapabilities(capabilities);
        if (selection is null)
            throw new OperationFailure(FailureCode.InvalidArgument, "A repository selection is required.");
        selection.Validate();
    }

    public static void ValidateCapabilities(IReadOnlyList<string> capabilities)
    {
        if (capabilities is null || capabilities.Count < 1 || capabilities.Any(x => !ClientScopes.IsKnown(x))
            || capabilities.Distinct(StringComparer.Ordinal).Count() != capabilities.Count)
            throw new OperationFailure(FailureCode.InvalidArgument, "Provide distinct known capabilities.");
        if (!capabilities.Any(x => x is ClientScopes.RepositoriesCodeRead or ClientScopes.RepositoriesDependenciesRead or ClientScopes.RepositoriesSecurityRead))
            throw new OperationFailure(FailureCode.InvalidArgument, "Choose at least one repository permission.");
        // Sending an AI message needs code read, so AI access alone would admit only conversation reads.
        if (capabilities.Contains(ClientScopes.AiInvoke) && !capabilities.Contains(ClientScopes.RepositoriesCodeRead))
            throw new OperationFailure(FailureCode.InvalidArgument, "AI access requires code read access.");
    }
}

[Operation("identity.api_keys.create_personal", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record CreatePersonalApiKeyRequest : IOperation<CreatePersonalApiKeyResponse>
{
    [Key(0)] public required string Label { get; init; }
    [Key(1)] public required IReadOnlyList<string> Capabilities { get; init; }
    [Key(2)] public required ResourceKindSelection RepositorySelection { get; init; }
    [Key(3)] public required DateTimeOffset ExpiresAt { get; init; }
    [Key(4)] public required ApiKeyPublicKey PublicKey { get; init; }
    /// <summary>Networks the key may be used from, within the workspace allowlist; null allows every network the workspace allows.</summary>
    [Key(5)] public IReadOnlyList<string>? Networks { get; init; }
    public void Validate()
    {
        ApiKeyRules.Validate(Label, Capabilities, RepositorySelection);
        if (Networks is not null) NetworkAllowlists.Parse(Networks, NetworkAllowlists.MaximumKeyEntries);
    }
}

[MessagePackObject]
public sealed record CreatePersonalApiKeyResponse
{
    [Key(0)] public required ApiKeyCreated Key { get; init; }
}

[Operation("identity.api_keys.create_service_account", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.ServiceAccountsWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record CreateServiceAccountApiKeyRequest : IOperation<CreateServiceAccountApiKeyResponse>
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required string Label { get; init; }
    [Key(2)] public required IReadOnlyList<string> Capabilities { get; init; }
    [Key(3)] public required ResourceKindSelection RepositorySelection { get; init; }
    [Key(4)] public DateTimeOffset? ExpiresAt { get; init; }
    [Key(5)] public required ApiKeyPublicKey PublicKey { get; init; }
    /// <summary>Networks the key may be used from, within the workspace allowlist; null allows every network the workspace allows.</summary>
    [Key(6)] public IReadOnlyList<string>? Networks { get; init; }
    public void Validate()
    {
        if (ActorId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A service-account actor is required.");
        ApiKeyRules.Validate(Label, Capabilities, RepositorySelection);
        if (Networks is not null) NetworkAllowlists.Parse(Networks, NetworkAllowlists.MaximumKeyEntries);
    }
}

[MessagePackObject]
public sealed record CreateServiceAccountApiKeyResponse
{
    [Key(0)] public required ApiKeyCreated Key { get; init; }
}

[Operation("identity.api_keys.replace_public_keys", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ReplaceApiKeyPublicKeysRequest : IOperation<ReplaceApiKeyPublicKeysResponse>
{
    [Key(0)] public required Guid ClientConnectionId { get; init; }
    [Key(1)] public required IReadOnlyList<string> RetainKeyIds { get; init; }
    [Key(2)] public required IReadOnlyList<ApiKeyPublicKey> AddPublicKeys { get; init; }
    [Key(3)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        if (ClientConnectionId == Guid.Empty || ExpectedRevision < 1 || RetainKeyIds is null || AddPublicKeys is null || RetainKeyIds.Count + AddPublicKeys.Count is < 1 or > 2
            || RetainKeyIds.Any(string.IsNullOrWhiteSpace) || RetainKeyIds.Distinct(StringComparer.Ordinal).Count() != RetainKeyIds.Count)
            throw new OperationFailure(FailureCode.InvalidArgument, "A key connection, positive revision and 1–2 retained or added keys are required.");
    }
}

/// <summary>
/// Replaces the networks an API key may be used from, or removes its list with null. The key's owner, or for a service account key a holder
/// of ServiceAccountsWrite, may change it. The workspace allowlist applies as well.
/// </summary>
[Operation("identity.api_keys.set_networks", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record SetApiKeyNetworksRequest : IOperation<SetApiKeyNetworksResponse>
{
    [Key(0)] public required Guid ClientConnectionId { get; init; }
    [Key(1)] public IReadOnlyList<string>? Networks { get; init; }
    [Key(2)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        if (ClientConnectionId == Guid.Empty || ExpectedRevision < 1)
            throw new OperationFailure(FailureCode.InvalidArgument, "A key connection and a positive revision are required.");
        if (Networks is not null) NetworkAllowlists.Parse(Networks, NetworkAllowlists.MaximumKeyEntries);
    }
}

[MessagePackObject]
public sealed record SetApiKeyNetworksResponse
{
    [Key(0)] public required Guid ClientConnectionId { get; init; }
    [Key(1)] public IReadOnlyList<string>? Networks { get; init; }
    [Key(2)] public required long Revision { get; init; }
}

[Operation("identity.api_keys.list_repository_choices", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record ListApiKeyRepositoryChoicesRequest : IOperation<ListApiKeyRepositoryChoicesResponse>
{
    [Key(0)] public Guid? ActorId { get; init; }
    [Key(1)] public required IReadOnlyList<string> Capabilities { get; init; }
    // Matches repositories whose name contains it, ignoring case.
    [Key(2)] public string? Query { get; init; }
    [Key(3)] public string? Cursor { get; init; }
    public void Validate()
    {
        if (ActorId == Guid.Empty || Query is { Length: > 200 } || Cursor is { Length: 0 or > 4096 })
            throw new OperationFailure(FailureCode.InvalidArgument, "A valid optional actor, a search of at most 200 characters and a cursor from a previous page are required.");
        ApiKeyRules.ValidateCapabilities(Capabilities);
    }
}

/// <summary>Which of the chosen repositories a key with these capabilities may not be limited to, by the rule its creation applies.</summary>
[Operation("identity.api_keys.check_repositories", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record CheckApiKeyRepositoriesRequest : IOperation<CheckApiKeyRepositoriesResponse>
{
    [Key(0)] public Guid? ActorId { get; init; }
    [Key(1)] public required IReadOnlyList<string> Capabilities { get; init; }
    [Key(2)] public required IReadOnlyList<long> RepositoryIds { get; init; }
    public void Validate()
    {
        if (ActorId == Guid.Empty || RepositoryIds.Count is < 1 or > ResourceKindSelection.MaximumResources || RepositoryIds.Any(x => x <= 0)
            || RepositoryIds.Distinct().Count() != RepositoryIds.Count)
            throw new OperationFailure(FailureCode.InvalidArgument, "A valid optional actor and 1–10,000 distinct repository IDs are required.");
        ApiKeyRules.ValidateCapabilities(Capabilities);
    }
}

[MessagePackObject]
public sealed record CheckApiKeyRepositoriesResponse
{
    [Key(0)] public required IReadOnlyList<long> UnavailableRepositoryIds { get; init; }
}

[MessagePackObject]
public sealed record ApiKeyRepositoryChoice
{
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string Name { get; init; }
}

[MessagePackObject]
public sealed record ListApiKeyRepositoryChoicesResponse
{
    [Key(0)] public required IReadOnlyList<ApiKeyRepositoryChoice> Repositories { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
    // For another actor's key, on the first page: the actor's eligible repositories the caller cannot see.
    [Key(2)] public int? HiddenRepositoryCount { get; init; }
}
