namespace Corfedo.Data.Entities.Catalog;

public sealed class DiscoveryRule
{
    public Guid RuleId { get; set; }
    public Guid TenantId { get; set; }
    public Guid ForgeConnectionId { get; set; }
    public string Name { get; set; } = "";
    public string? Owner { get; set; }
    public bool IncludeArchived { get; set; }
    public bool Enabled { get; set; } = true;
    public long Revision { get; set; } = 1;
    public long RunGeneration { get; set; }
    // The number of entries of a list rule; null for a namespace rule.
    public int? ListSize { get; set; }
    // Repository globs of a namespace rule; empty for a list rule.
    public string[] Include { get; set; } = [];
    public string[] Exclude { get; set; } = [];
    // Repositories this rule links get their first build without a manual request.
    public bool IndexAutomatically { get; set; }
}

public enum DiscoveryEntryResult { Added, AlreadyPresent, NotFound, NoAccess, Excluded, InvalidResponse }
// One repository of a list rule, with the outcome of the latest run that checked it.
public sealed class DiscoveryRuleEntry
{
    public Guid TenantId { get; set; }
    public Guid RuleId { get; set; }
    public int Position { get; set; }
    public string Name { get; set; } = "";
    public DiscoveryEntryResult? Outcome { get; set; }
    public long? RepositoryId { get; set; }
    public DateTimeOffset? CheckedAt { get; set; }
}

public enum DiscoveryState { Active, Completed, LimitReached, Cancelled }
public sealed class DiscoveryRun
{
    public Guid RunId { get; set; }
    public Guid TenantId { get; set; }
    public Guid RuleId { get; set; }
    public long RuleRevision { get; set; }
    public long ConnectionRevision { get; set; }
    public long Generation { get; set; }
    public DiscoveryState State { get; set; }
    public int NextPage { get; set; } = 1;
    public string? ProviderCursor { get; set; }
    public int RepositoriesSeen { get; set; }
    public int RepositoriesSelected { get; set; }
    // Repositories first linked to the rule by this run, and the rule's links a completed run did not see, less one for each list
    // entry whose response could not be read.
    public int RepositoriesAdded { get; set; }
    public int RepositoriesNoLongerMatched { get; set; }
    // List entries the run did not select: not found, no access, archived, disabled or an unreadable response.
    public int RepositoriesUnavailable { get; set; }
    // The last provider failure of this run; cleared when a later page is accepted.
    public ForgeErrorCategory? FailureCategory { get; set; }
    public DateTimeOffset? FailedAt { get; set; }
    // The run waits for a rate limit until this time; other work of the connection continues.
    public DateTimeOffset? NotBefore { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public SyncTrigger Trigger { get; set; }
    // The member who requested a manual run.
    public Guid? RequestedBy { get; set; }
}

public enum ChangeCheckState { Active, Completed, Cancelled }
/// <summary>A change check of a connection's repositories, processed in repository order. Quiet scheduled runs are removed when they complete.</summary>
public sealed class ChangeCheckRun
{
    public Guid RunId { get; set; }
    public Guid TenantId { get; set; }
    public Guid ForgeConnectionId { get; set; }
    public long ConnectionRevision { get; set; }
    public SyncTrigger Trigger { get; set; }
    public Guid? RequestedBy { get; set; }
    public ChangeCheckState State { get; set; }
    // The last repository processed; the next slice continues after it.
    public long LastRepositoryId { get; set; }
    // The repositories the run covers, counted when it starts.
    public int RepositoriesToCheck { get; set; }
    public int RepositoriesChecked { get; set; }
    public int RepositoriesChanged { get; set; }
    public int BuildsRequested { get; set; }
    public int RepositoriesFailed { get; set; }
    // A failure that ended the run, such as a rejected credential.
    public ForgeErrorCategory? FailureCategory { get; set; }
    // The run waits for a rate limit until this time; other work of the connection continues.
    public DateTimeOffset? NotBefore { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class DiscoveryLink
{
    public Guid TenantId { get; set; }
    public Guid RuleId { get; set; }
    public long RepositoryId { get; set; }
    public Guid LastSeenRunId { get; set; }
}
