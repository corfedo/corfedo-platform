using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using System.Text.Json.Serialization;
using MessagePack;

namespace Corfedo.Contracts.Sources;

public enum SourceProvider { GitHub, GitLab, BitbucketCloud, Gitea, Forgejo, AzureDevOps, GenericGit, Gerrit }
/// <summary>How a connection authenticates to its forge. Each kind has one credential input record.</summary>
public enum SourceCredentialKind { GitHubApp, GitHubToken, GitLabToken, GiteaToken, BitbucketCloudToken, AzureDevOpsToken, GerritToken }
/// <summary>Classified failure of a forge call; provider response bodies are never returned.</summary>
public enum SourceErrorCategory { CredentialRejected, CredentialExpired, InsufficientAccess, NotFound, RateLimited, Unreachable, InvalidResponse }
public enum SourceHealth { Healthy, NeedsAttention, Disabled }
/// <summary>Live change events: Unsupported when the credential kind cannot receive them, NotConfigured otherwise until a receiver exists.</summary>
public enum SourceLiveSync { Unsupported, NotConfigured }

/// <summary>A write-only credential; exactly the record of the connection's credential kind.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(GitHubAppCredentialInput), "gitHubApp")]
[JsonDerivedType(typeof(GitHubTokenCredentialInput), "gitHubToken")]
[JsonDerivedType(typeof(GitLabTokenCredentialInput), "gitLabToken")]
[JsonDerivedType(typeof(GiteaTokenCredentialInput), "giteaToken")]
[JsonDerivedType(typeof(BitbucketCloudTokenCredentialInput), "bitbucketCloudToken")]
[JsonDerivedType(typeof(AzureDevOpsTokenCredentialInput), "azureDevOpsToken")]
[JsonDerivedType(typeof(GerritTokenCredentialInput), "gerritToken")]
[Union(0, typeof(GitHubAppCredentialInput))]
[Union(1, typeof(GitHubTokenCredentialInput))]
[Union(2, typeof(GitLabTokenCredentialInput))]
[Union(3, typeof(GiteaTokenCredentialInput))]
[Union(4, typeof(BitbucketCloudTokenCredentialInput))]
[Union(5, typeof(AzureDevOpsTokenCredentialInput))]
[Union(6, typeof(GerritTokenCredentialInput))]
public abstract record SourceCredentialInput
{
    [IgnoreMember, JsonIgnore] public abstract SourceCredentialKind Kind { get; }
    public abstract void Validate();

    /// <summary>Tokens are printable ASCII within the engine's Git password bound.</summary>
    protected static void RequireToken(string? token, string message)
    {
        if (token is not { Length: >= 1 and <= 4096 } || token.Any(c => c is <= ' ' or > '~'))
            throw new OperationFailure(FailureCode.InvalidArgument, message);
    }

    /// <summary>Account values: a bounded, trimmed name without control characters.</summary>
    protected static void RequireName(string? value, int maximum, string message)
    {
        if (value is null || value.Length < 1 || value.Length > maximum || value.Any(char.IsControl) || value.Trim() != value)
            throw new OperationFailure(FailureCode.InvalidArgument, message);
    }
}

[MessagePackObject]
public sealed record GitHubAppCredentialInput : SourceCredentialInput
{
    [IgnoreMember, JsonIgnore] public override SourceCredentialKind Kind => SourceCredentialKind.GitHubApp;
    [Key(0)] public required long AppId { get; init; }
    [Key(1)] public required long InstallationId { get; init; }
    [Key(2)] public required string PrivateKeyPem { get; init; }
    public override string ToString() => "GitHubAppCredentialInput { [redacted] }";
    public override void Validate()
    {
        if (AppId <= 0 || InstallationId <= 0 || PrivateKeyPem is null || PrivateKeyPem.Length is < 1 or > 16384)
            throw new OperationFailure(FailureCode.InvalidArgument, "A GitHub App ID, installation ID and bounded private key are required.");
    }
}

/// <summary>A GitHub fine-grained or classic personal access token.</summary>
[MessagePackObject]
public sealed record GitHubTokenCredentialInput : SourceCredentialInput
{
    [IgnoreMember, JsonIgnore] public override SourceCredentialKind Kind => SourceCredentialKind.GitHubToken;
    [Key(0)] public required string Token { get; init; }
    public override string ToString() => "GitHubTokenCredentialInput { [redacted] }";
    public override void Validate() => RequireToken(Token, "A GitHub token is required.");
}

/// <summary>A GitLab personal, group or project access token with read_api and read_repository (or api) scopes.</summary>
[MessagePackObject]
public sealed record GitLabTokenCredentialInput : SourceCredentialInput
{
    [IgnoreMember, JsonIgnore] public override SourceCredentialKind Kind => SourceCredentialKind.GitLabToken;
    [Key(0)] public required string Token { get; init; }
    public override string ToString() => "GitLabTokenCredentialInput { [redacted] }";
    public override void Validate() => RequireToken(Token, "A GitLab token is required.");
}

/// <summary>A Gitea or Forgejo access token and the account name it belongs to, which Git uses as the username.</summary>
[MessagePackObject]
public sealed record GiteaTokenCredentialInput : SourceCredentialInput
{
    [IgnoreMember, JsonIgnore] public override SourceCredentialKind Kind => SourceCredentialKind.GiteaToken;
    [Key(0)] public required string Username { get; init; }
    [Key(1)] public required string Token { get; init; }
    public override string ToString() => "GiteaTokenCredentialInput { [redacted] }";
    public override void Validate()
    {
        RequireName(Username, 256, "The Gitea or Forgejo account name is required.");
        RequireToken(Token, "A Gitea or Forgejo token is required.");
    }
}

/// <summary>A Bitbucket Cloud access token or scoped API token and the workspace discovery lists by default.</summary>
[MessagePackObject]
public sealed record BitbucketCloudTokenCredentialInput : SourceCredentialInput
{
    [IgnoreMember, JsonIgnore] public override SourceCredentialKind Kind => SourceCredentialKind.BitbucketCloudToken;
    [Key(0)] public required string Workspace { get; init; }
    [Key(1)] public required string Token { get; init; }
    public override string ToString() => "BitbucketCloudTokenCredentialInput { [redacted] }";
    public override void Validate()
    {
        RequireName(Workspace, 128, "The Bitbucket workspace slug is required.");
        RequireToken(Token, "A Bitbucket token is required.");
    }
}

/// <summary>An Azure DevOps organization-scoped personal access token with Code (Read) scope, and its organization.</summary>
[MessagePackObject]
public sealed record AzureDevOpsTokenCredentialInput : SourceCredentialInput
{
    [IgnoreMember, JsonIgnore] public override SourceCredentialKind Kind => SourceCredentialKind.AzureDevOpsToken;
    [Key(0)] public required string Organization { get; init; }
    [Key(1)] public required string Token { get; init; }
    public override string ToString() => "AzureDevOpsTokenCredentialInput { [redacted] }";
    public override void Validate()
    {
        RequireName(Organization, 50, "The Azure DevOps organization is required.");
        RequireToken(Token, "An Azure DevOps token is required.");
    }
}

/// <summary>A Gerrit access token (or HTTP password) and the account name it belongs to, which REST and Git use as the username.</summary>
[MessagePackObject]
public sealed record GerritTokenCredentialInput : SourceCredentialInput
{
    [IgnoreMember, JsonIgnore] public override SourceCredentialKind Kind => SourceCredentialKind.GerritToken;
    [Key(0)] public required string Username { get; init; }
    [Key(1)] public required string Token { get; init; }
    public override string ToString() => "GerritTokenCredentialInput { [redacted] }";
    public override void Validate()
    {
        RequireName(Username, 256, "The Gerrit account name is required.");
        RequireToken(Token, "A Gerrit token is required.");
    }
}

/// <summary>
/// Creates a connection (no ID, expected revision 0, credential required) or changes one. Provider, origin and credential kind are
/// immutable; a null origin selects the provider's first allowed origin for a new connection and keeps the origin of an existing one.
/// A supplied credential is checked with the forge before it is stored and replaces the previous one.
/// </summary>
[Operation("catalog.forge_connections.save", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Steps)]
[MessagePackObject]
public sealed record SaveForgeConnectionRequest : IOperation<SaveForgeConnectionResponse>
{
    [Key(0)] public Guid? ForgeConnectionId { get; init; }
    [Key(1)] public long ExpectedRevision { get; init; }
    [Key(2)] public required SourceProvider Provider { get; init; }
    [Key(3)] public required SourceCredentialKind CredentialKind { get; init; }
    [Key(4)] public required string Name { get; init; }
    [Key(5)] public string? ForgeOrigin { get; init; }
    [Key(6)] public bool Enabled { get; init; } = true;
    [Key(7)] public SourceCredentialInput? Credential { get; init; }
    public override string ToString() => "SaveForgeConnection { [redacted] }";
    public void Validate() => _ = Canonicalize();
    public SaveForgeConnectionRequest Canonicalize()
    {
        if (ForgeConnectionId == Guid.Empty || (ForgeConnectionId.HasValue ? ExpectedRevision <= 0 : ExpectedRevision != 0)
            || (!ForgeConnectionId.HasValue && Credential is null) || !Enum.IsDefined(Provider) || !Enum.IsDefined(CredentialKind)
            || string.IsNullOrWhiteSpace(Name) || Name.Length > 200 || Name.Any(char.IsControl) || ForgeOrigin is { Length: < 1 or > 512 })
            throw new OperationFailure(FailureCode.InvalidArgument, "A named forge connection, origin and matching revision are required; new connections require a credential.");
        if (Credential is not null && Credential.Kind != CredentialKind)
            throw new OperationFailure(FailureCode.InvalidArgument, "The credential does not match the connection's credential kind.");
        Credential?.Validate();
        return this with { Name = Name.Trim() };
    }
}

[MessagePackObject]
public sealed record SaveForgeConnectionResponse
{
    [Key(0)] public required ForgeConnectionSnapshot Connection { get; init; }
}

[Operation("catalog.forge_connections.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesRead, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record ListForgeConnectionsRequest : IOperation<ListForgeConnectionsResponse>;
[MessagePackObject]
public sealed record ListForgeConnectionsResponse
{
    [Key(0)] public required IReadOnlyList<ForgeConnectionSnapshot> Connections { get; init; }
}

[Operation("catalog.forge_connections.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesRead, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record GetForgeConnectionRequest : IOperation<GetForgeConnectionResponse>
{
    [Key(0)] public required Guid ForgeConnectionId { get; init; }
    public void Validate() => ForgeConnectionRules.Connection(ForgeConnectionId);
}
[MessagePackObject]
public sealed record GetForgeConnectionResponse
{
    [Key(0)] public required ForgeConnectionSnapshot Connection { get; init; }
}

/// <summary>Checks the stored credential with the forge and records the outcome as the connection's health.</summary>
[Operation("catalog.forge_connections.test", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Steps)]
[MessagePackObject]
public sealed record TestForgeConnectionRequest : IOperation<TestForgeConnectionResponse>
{
    [Key(0)] public required Guid ForgeConnectionId { get; init; }
    public void Validate() => ForgeConnectionRules.Connection(ForgeConnectionId);
}
[MessagePackObject]
public sealed record TestForgeConnectionResponse
{
    [Key(0)] public required bool Succeeded { get; init; }
    [Key(1)] public SourceErrorCategory? ErrorCategory { get; init; }
    [Key(2)] public required ForgeConnectionSnapshot Connection { get; init; }
}

/// <summary>
/// Deletes a connection with its discovery rules, runs and links, its repository links and its stored credentials. Repositories
/// remain and keep their published builds; one without another eligible connection cannot be rebuilt.
/// </summary>
[Operation("catalog.forge_connections.delete", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.SourcesWrite, Check = EntitlementCheck.Locked)]
[MessagePackObject]
public sealed record DeleteForgeConnectionRequest : IOperation<DeleteForgeConnectionResponse>
{
    [Key(0)] public required Guid ForgeConnectionId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        ForgeConnectionRules.Connection(ForgeConnectionId);
        if (ExpectedRevision <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "The connection's expected revision is required.");
    }
}
[MessagePackObject]
public sealed record DeleteForgeConnectionResponse
{
    [Key(0)] public required int RemovedRuleCount { get; init; }
    [Key(1)] public required int RemovedRunCount { get; init; }
    /// <summary>Links between the removed rules and the repositories they selected.</summary>
    [Key(2)] public required int RemovedDiscoveryLinkCount { get; init; }
    [Key(3)] public required int RemovedRepositoryLinkCount { get; init; }
}

[MessagePackObject]
public sealed record ForgeConnectionSnapshot
{
    [Key(0)] public required Guid ForgeConnectionId { get; init; }
    [Key(1)] public required SourceProvider Provider { get; init; }
    [Key(2)] public required SourceCredentialKind CredentialKind { get; init; }
    [Key(3)] public required string Name { get; init; }
    [Key(4)] public required string ForgeOrigin { get; init; }
    [Key(5)] public required bool Enabled { get; init; }
    [Key(6)] public required long Revision { get; init; }
    [Key(7)] public required SourceHealth Health { get; init; }
    [Key(8)] public DateTimeOffset? LastCheckedAt { get; init; }
    [Key(9)] public DateTimeOffset? LastSucceededAt { get; init; }
    [Key(10)] public SourceErrorCategory? LastErrorCategory { get; init; }
    [Key(11)] public DateTimeOffset? LastErrorAt { get; init; }
    [Key(12)] public DateTimeOffset? CredentialExpiresAt { get; init; }
    [Key(13)] public required DateTimeOffset CredentialRotatedAt { get; init; }
    [Key(14)] public required SourceLiveSync LiveSync { get; init; }
    /// <summary>Repositories linked to this connection.</summary>
    [Key(15)] public required int RepositoryCount { get; init; }
    /// <summary>Start of the most recent discovery run of any of the connection's rules.</summary>
    [Key(16)] public DateTimeOffset? LastDiscoveryAt { get; init; }
    /// <summary>Scheduled intervals in minutes; null is manual only.</summary>
    [Key(17)] public int? ChangeCheckMinutes { get; init; }
    [Key(18)] public int? DiscoveryMinutes { get; init; }
    /// <summary>The shortest intervals the installation allows for the provider.</summary>
    [Key(19)] public required int MinimumChangeCheckMinutes { get; init; }
    [Key(20)] public required int MinimumDiscoveryMinutes { get; init; }
    [Key(21)] public DateTimeOffset? LastChangeCheckAt { get; init; }
    /// <summary>When scheduled work is next due; null for manual only and for a schedule that has never run, which is due at the next dispatch.</summary>
    [Key(22)] public DateTimeOffset? NextChangeCheckAt { get; init; }
    [Key(23)] public DateTimeOffset? NextDiscoveryAt { get; init; }
    /// <summary>The provider limit of the connection's budget scope is exhausted until this time.</summary>
    [Key(24)] public DateTimeOffset? RateLimitedUntil { get; init; }
}

internal static class ForgeConnectionRules
{
    public static void Connection(Guid connectionId)
    {
        if (connectionId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A forge connection is required.");
    }
}
