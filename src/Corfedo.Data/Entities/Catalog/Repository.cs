namespace Corfedo.Data.Entities.Catalog;

public enum ForgeProvider { GitHub = 0, GitLab = 1, BitbucketCloud = 2, Gitea = 3, Forgejo = 4, AzureDevOps = 5, GenericGit = 6, Gerrit = 7 }
/// <summary>How a connection authenticates to its forge; the adapter registry maps each kind to its providers and secret purpose.</summary>
public enum ForgeCredentialKind { GitHubApp = 0, GitHubToken = 1, GitLabToken = 2, GiteaToken = 3, BitbucketCloudToken = 4, AzureDevOpsToken = 5, GerritToken = 6 }
/// <summary>Classified outcome of a failed forge call; provider response bodies are never stored.</summary>
public enum ForgeErrorCategory { CredentialRejected = 0, CredentialExpired = 1, InsufficientAccess = 2, NotFound = 3, RateLimited = 4, Unreachable = 5, InvalidResponse = 6 }
public enum RepositoryLifecycle { Active, Deleting, Deleted }
// Forge internal visibility is stored as Private.
public enum RepositoryVisibility { Private, Public }

public sealed class Repository
{
    public long RepositoryId { get; set; }
    public Guid TenantId { get; set; }
    public ForgeProvider Provider { get; set; }
    public string ForgeOrigin { get; set; } = "";
    public string ExternalRepositoryId { get; set; } = "";
    // The provider's GraphQL global ID (GitHub node ID, GitLab gid), which batch resolution addresses; null for forges without
    // GraphQL. Not part of the identity or the repository's revision.
    public string? ExternalGlobalId { get; set; }
    public string CurrentName { get; set; } = "";
    public string CloneUrl { get; set; } = "";
    public RepositoryLifecycle Lifecycle { get; set; }
    public bool IndexingEnabled { get; set; } = true;
    // Forge metadata from discovery; repositories without it are unarchived, private non-forks.
    public bool Archived { get; set; }
    public bool Fork { get; set; }
    public RepositoryVisibility Visibility { get; set; }
    public long DesiredGeneration { get; set; }
    public long Revision { get; set; } = 1;
    // The latest change check: when it ran, the commit it saw and its failure. Not part of the repository's revision. A check without a
    // commit or a failure found the repository without commits.
    public DateTimeOffset? LastCheckedAt { get; set; }
    public string? LastSeenCommit { get; set; }
    public ForgeErrorCategory? LastCheckFailure { get; set; }
    public DateTimeOffset? LastCheckFailedAt { get; set; }
    // When the repository became gone from its forge: every eligible connection link is missing, and this is the latest of their
    // MissingSince. Derived from the links by Sources (RepositoryForgePresence) whenever they are written.
    public DateTimeOffset? GoneSince { get; private set; }
}

public sealed class ForgeConnection
{
    public Guid ForgeConnectionId { get; set; }
    public Guid TenantId { get; set; }
    public ForgeProvider Provider { get; set; }
    public string ForgeOrigin { get; set; } = "";
    public string Name { get; set; } = "";
    public Guid CredentialRef { get; set; }
    public ForgeCredentialKind CredentialKind { get; set; }
    public bool Enabled { get; set; } = true;
    public long Revision { get; set; } = 1;
    // Health of the stored credential. Recorded by every forge call that uses it; not part of the connection's revision.
    public DateTimeOffset? LastCheckedAt { get; set; }
    public DateTimeOffset? LastSucceededAt { get; set; }
    public ForgeErrorCategory? LastErrorCategory { get; set; }
    public DateTimeOffset? LastErrorAt { get; set; }
    public DateTimeOffset? CredentialExpiresAt { get; set; }
    public DateTimeOffset CredentialRotatedAt { get; set; }
    // The provider identity whose rate limits the credential spends, from the latest successful credential check.
    public string BudgetScope { get; set; } = "";
    // How change checks resolve revisions, from the latest connection test that could probe the forge's GraphQL API; null until
    // one could, which resolves through GraphQL.
    public RevisionResolution? RevisionResolution { get; set; }
    // Scheduled synchronization intervals in minutes; null is manual only.
    public int? ChangeCheckMinutes { get; set; } = 15;
    public int? DiscoveryMinutes { get; set; } = 360;
    // Synchronization state, not part of the connection's revision: when scheduled work was last started, when a change check
    // last completed, the earliest time the next slice may run, when the connection last had a turn of its budget scope and which
    // category of work (trigger and kind) its last slice did.
    public DateTimeOffset? ScheduledCheckAt { get; set; }
    public DateTimeOffset? ScheduledDiscoveryAt { get; set; }
    public DateTimeOffset? LastChangeCheckAt { get; set; }
    public DateTimeOffset? SyncNotBefore { get; set; }
    public DateTimeOffset? SyncServedAt { get; set; }
    public SyncTrigger? LastSyncTrigger { get; set; }
    public SyncRunKind? LastSyncSlice { get; set; }
}

public enum SyncRunKind { Discovery, ChangeCheck }
/// <summary>How a connection's change checks resolve revisions: batched GraphQL queries, or one REST resolution per repository for a
/// forge whose GraphQL API is missing or lacks fields the query uses.</summary>
public enum RevisionResolution { GraphQL, Rest }
public enum SyncTrigger { Scheduled, Manual }

/// <summary>The latest rate-limit observation of one provider bucket of a budget scope, shared by every connection of the scope.</summary>
public sealed class ForgeThrottle
{
    public string BudgetScope { get; set; } = "";
    public string Bucket { get; set; } = "";
    public long? Remaining { get; set; }
    public long? Limit { get; set; }
    public DateTimeOffset? ResetAt { get; set; }
    public DateTimeOffset? BlockedUntil { get; set; }
    public DateTimeOffset ObservedAt { get; set; }
}

public sealed class RepositoryConnection
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public Guid ForgeConnectionId { get; set; }
    public int Priority { get; set; }
    public bool Eligible { get; set; } = true;
    // When a lookup by forge ID through this connection last answered not found; cleared when the connection sees the repository.
    public DateTimeOffset? MissingSince { get; set; }
}
