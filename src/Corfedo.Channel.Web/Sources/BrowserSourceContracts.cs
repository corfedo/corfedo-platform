using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of the forge connection, discovery, repository directory, index configuration and build contracts. Repository IDs, revisions and
// forge numeric identifiers are decimal strings.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserForgeProvider>))]
public enum BrowserForgeProvider { GitHub, GitLab, BitbucketCloud, Gitea, Forgejo, AzureDevOps, GenericGit, Gerrit }
/// <summary>How a connection authenticates to its forge. Each kind has its own credential object in <see cref="BrowserForgeCredential"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserForgeCredentialKind>))]
public enum BrowserForgeCredentialKind { GitHubApp, GitHubToken, GitLabToken, GiteaToken, BitbucketCloudToken, AzureDevOpsToken, GerritToken }
/// <summary>Classified failure of a forge call.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserForgeErrorCategory>))]
public enum BrowserForgeErrorCategory { CredentialRejected, CredentialExpired, InsufficientAccess, NotFound, RateLimited, Unreachable, InvalidResponse }
/// <summary>NeedsAttention: the last forge call failed with a credential, access, not-found or invalid-response category, or the credential expires soon.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserForgeHealth>))]
public enum BrowserForgeHealth { Healthy, NeedsAttention, Disabled }
/// <summary>Live change events: Unsupported when the credential kind cannot receive them.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserForgeLiveSync>))]
public enum BrowserForgeLiveSync { Unsupported, NotConfigured }
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserGitHubTokenCredential
{
    public required string Token { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserGitLabTokenCredential
{
    public required string Token { get; init; }
}
/// <summary>A Gitea or Forgejo token and the account name it belongs to.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserGiteaTokenCredential
{
    public required string Username { get; init; }
    public required string Token { get; init; }
}
/// <summary>A Bitbucket Cloud access token or API token and the workspace discovery lists by default.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserBitbucketCloudTokenCredential
{
    public required string Workspace { get; init; }
    public required string Token { get; init; }
}
/// <summary>An organization-scoped Azure DevOps personal access token and its organization.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserAzureDevOpsTokenCredential
{
    public required string Organization { get; init; }
    public required string Token { get; init; }
}
/// <summary>A Gerrit access token or HTTP password and the account name it belongs to.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserGerritTokenCredential
{
    public required string Username { get; init; }
    public required string Token { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserGitHubAppCredential
{
    public required string AppId { get; init; }
    public required string InstallationId { get; init; }
    public required string PrivateKeyPem { get; init; }
}
/// <summary>A write-only credential: exactly the object named by the connection's credential kind.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserForgeCredential
{
    public BrowserGitHubAppCredential? GitHubApp { get; init; }
    public BrowserGitHubTokenCredential? GitHubToken { get; init; }
    public BrowserGitLabTokenCredential? GitLabToken { get; init; }
    public BrowserGiteaTokenCredential? GiteaToken { get; init; }
    public BrowserBitbucketCloudTokenCredential? BitbucketCloudToken { get; init; }
    public BrowserAzureDevOpsTokenCredential? AzureDevOpsToken { get; init; }
    public BrowserGerritTokenCredential? GerritToken { get; init; }
}
/// <summary>
/// Creates a connection (expected revision "0", credential required) or changes one (credential omitted keeps the current one).
/// A supplied credential is checked with the forge before it is saved; a rejected check fails the save.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserForgeConnectionSave
{
    public required BrowserForgeProvider Provider { get; init; }
    public required BrowserForgeCredentialKind CredentialKind { get; init; }
    public required string Name { get; init; }
    /// <summary>The forge origin, for example https://github.com. Omitted: the provider's default origin for a new connection and the
    /// current origin for a change.</summary>
    public string? ForgeOrigin { get; init; }
    public bool Enabled { get; init; } = true;
    public BrowserForgeCredential? Credential { get; init; }
    public required string ExpectedRevision { get; init; }
}
/// <summary>A connection with its health and counts. Credentials are never returned; only their rotation time and known expiry.</summary>
public sealed record BrowserForgeConnection
{
    public required Guid ForgeConnectionId { get; init; }
    public required BrowserForgeProvider Provider { get; init; }
    public required BrowserForgeCredentialKind CredentialKind { get; init; }
    public required string Name { get; init; }
    public required string ForgeOrigin { get; init; }
    public required bool Enabled { get; init; }
    public required string Revision { get; init; }
    public required BrowserForgeHealth Health { get; init; }
    public DateTimeOffset? LastCheckedAt { get; init; }
    public DateTimeOffset? LastSucceededAt { get; init; }
    /// <summary>The most recent failure category; cleared by a later successful forge call.</summary>
    public BrowserForgeErrorCategory? LastErrorCategory { get; init; }
    public DateTimeOffset? LastErrorAt { get; init; }
    public DateTimeOffset? CredentialExpiresAt { get; init; }
    public required DateTimeOffset CredentialRotatedAt { get; init; }
    public required BrowserForgeLiveSync LiveSync { get; init; }
    public required int RepositoryCount { get; init; }
    /// <summary>Start of the most recent discovery run of any of the connection's rules.</summary>
    public DateTimeOffset? LastDiscoveryAt { get; init; }
    /// <summary>Scheduled intervals in minutes; absent is manual only.</summary>
    public int? ChangeCheckMinutes { get; init; }
    public int? DiscoveryMinutes { get; init; }
    /// <summary>The shortest intervals the installation allows for the connection's forge.</summary>
    public required int MinimumChangeCheckMinutes { get; init; }
    public required int MinimumDiscoveryMinutes { get; init; }
    public DateTimeOffset? LastChangeCheckAt { get; init; }
    /// <summary>When scheduled work is next due; absent for manual only or a disabled connection.</summary>
    public DateTimeOffset? NextChangeCheckAt { get; init; }
    public DateTimeOffset? NextDiscoveryAt { get; init; }
    /// <summary>The forge's rate limit for this connection's credential is exhausted until this time.</summary>
    public DateTimeOffset? RateLimitedUntil { get; init; }
}
/// <summary>
/// The connection's synchronization schedule: check for changes every 15, 60, 360 or 1440 minutes and find new repositories every
/// 60, 360 or 1440 minutes, or omit an interval for manual only. Intervals below the connection's minimums are rejected.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserForgeSyncSave
{
    public int? ChangeCheckMinutes { get; init; }
    public int? DiscoveryMinutes { get; init; }
    public required string ExpectedRevision { get; init; }
}
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSyncKind>))]
public enum BrowserSyncKind { Discovery, ChangeCheck }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSyncTrigger>))]
public enum BrowserSyncTrigger { Scheduled, Manual }
/// <summary>LimitReached ends a discovery run at its page bound; Cancelled ends a run whose rule or connection changed or whose credential failed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSyncStatus>))]
public enum BrowserSyncStatus { Active, Completed, LimitReached, Cancelled }
/// <summary>Requests discovery (every enabled rule, or one rule) or a change check; the response is the run to follow.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserForgeSyncRequest
{
    public required BrowserSyncKind Kind { get; init; }
    public Guid? RuleId { get; init; }
}
/// <summary>A discovery or change-check run. Discovery counts apply to discovery runs and check counts to change checks.</summary>
public sealed record BrowserSyncRun
{
    public required Guid RunId { get; init; }
    public required BrowserSyncKind Kind { get; init; }
    public required Guid ForgeConnectionId { get; init; }
    public Guid? RuleId { get; init; }
    public string? RuleName { get; init; }
    public required BrowserSyncTrigger Trigger { get; init; }
    /// <summary>The member who requested a manual run, with their name when known.</summary>
    public Guid? RequestedBy { get; init; }
    public string? RequestedByName { get; init; }
    public required BrowserSyncStatus Status { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    /// <summary>The last forge failure: of the latest discovery page (cleared by a later accepted page) or the one that ended a check.</summary>
    public BrowserForgeErrorCategory? FailureCategory { get; init; }
    /// <summary>An active run waits for the forge's rate limit or a retry until this time.</summary>
    public DateTimeOffset? WaitingUntil { get; init; }
    public required int RepositoriesSeen { get; init; }
    public required int RepositoriesSelected { get; init; }
    /// <summary>Repositories first linked to the rule by this run.</summary>
    public required int RepositoriesAdded { get; init; }
    /// <summary>The rule's repositories a completed run did not see; they are kept.</summary>
    public required int RepositoriesNoLongerMatched { get; init; }
    /// <summary>List entries the run did not select: not found, no access, archived (unless included) or disabled.</summary>
    public required int RepositoriesUnavailable { get; init; }
    public required int RepositoriesChecked { get; init; }
    /// <summary>The repositories a change check covers, counted when it starts.</summary>
    public required int RepositoriesToCheck { get; init; }
    public required int RepositoriesChanged { get; init; }
    public required int BuildsRequested { get; init; }
    public required int RepositoriesFailed { get; init; }
}
/// <summary>Discovery and change-check runs newest first.</summary>
public sealed record BrowserSyncActivity
{
    public required IReadOnlyList<BrowserSyncRun> Runs { get; init; }
    public string? NextCursor { get; init; }
}
public sealed record BrowserForgeConnections
{
    public required IReadOnlyList<BrowserForgeConnection> Connections { get; init; }
}
/// <summary>The outcome of checking the stored credential; the connection includes the recorded health.</summary>
public sealed record BrowserForgeConnectionTest
{
    public required bool Succeeded { get; init; }
    public BrowserForgeErrorCategory? ErrorCategory { get; init; }
    public required BrowserForgeConnection Connection { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserForgeConnectionDelete
{
    public required string ExpectedRevision { get; init; }
}
/// <summary>What deleting a connection removed. Repositories remain and keep serving their last published build.</summary>
public sealed record BrowserForgeConnectionDeleted
{
    public required int RemovedRuleCount { get; init; }
    public required int RemovedRunCount { get; init; }
    public required int RemovedDiscoveryLinkCount { get; init; }
    public required int RemovedRepositoryLinkCount { get; init; }
}

/// <summary>Whether search can use the repository now, whether indexing is on or off; every value but Searchable says why not.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserRepositoryStatus>))]
public enum BrowserRepositoryStatus { Searchable, Unavailable, Indexing, Failed, NotIndexed }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserRepositoryBuildState>))]
public enum BrowserRepositoryBuildState { InProgress, Failed }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserRepositoryDirectorySort>))]
public enum BrowserRepositoryDirectorySort { Name, LastPublished, LastCommit }
/// <summary>What a repository listing requires of the caller: knowing the repository, or reading its code, dependencies or security findings.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserRepositoryListAccess>))]
public enum BrowserRepositoryListAccess { Metadata, Code, Dependencies, Security }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserRepositoryIndexingPhase>))]
public enum BrowserRepositoryIndexingPhase { Queued, Fetching, Extracting, Indexing, Uploading, Reporting, Publishing }

/// <summary>The repository's current build while it is not the published one: preparing, with its phase, or failed.</summary>
public sealed record BrowserRepositoryBuild
{
    public required BrowserRepositoryBuildState State { get; init; }
    public BrowserRepositoryIndexingPhase? Phase { get; init; }
}

/// <summary>
/// A repository directory row: canonical name, forge flags, whether the caller can read its code, status, whether indexing is on, the current
/// build while it is not the published one, and the published build (absent when nothing is published).
/// </summary>
public sealed record BrowserRepositoryDirectoryEntry
{
    public required string RepositoryId { get; init; }
    public required string Name { get; init; }
    public required string Provider { get; init; }
    public required string ForgeHost { get; init; }
    public required bool CodeReadable { get; init; }
    public required BrowserRepositoryStatus Status { get; init; }
    public BrowserRepositoryBuild? Build { get; init; }
    public Guid? PublishedBuildId { get; init; }
    public string? PublishedCommit { get; init; }
    /// <summary>Committer date of the published commit.</summary>
    public DateTimeOffset? PublishedCommitDate { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }
    /// <summary>The latest change check: when it ran, the commit it saw and its failure. Present only with the repository's IndexingRead.</summary>
    public DateTimeOffset? LastCheckedAt { get; init; }
    public string? LastSeenCommit { get; init; }
    public BrowserForgeErrorCategory? LastCheckFailure { get; init; }
    public DateTimeOffset? LastCheckFailedAt { get; init; }
    /// <summary>The current build failed at the latest commit seen; it is not retried until a new commit or a manual request.</summary>
    public required bool FailedAtLatestCommit { get; init; }
    /// <summary>Since when no connection finds the repository on its forge; set only in the gone listing.</summary>
    public DateTimeOffset? GoneSince { get; init; }
    /// <summary>Archived, fork and public as discovery last read them from the forge; forge internal visibility is private.</summary>
    public required bool Archived { get; init; }
    public required bool Fork { get; init; }
    public required bool Public { get; init; }
    public required bool IndexingEnabled { get; init; }
}
/// <summary>
/// How many repositories the caller can identify there are, in total, per status and per state of a current build that is not the published
/// one, how many have indexing turned off, and how many are gone from their forge; gone repositories count only in Gone. Statuses and build
/// states without repositories are left out.
/// </summary>
public sealed record BrowserRepositoryDirectorySummary
{
    public required long Total { get; init; }
    public required IReadOnlyList<BrowserRepositoryStatusCount> Statuses { get; init; }
    public required IReadOnlyList<BrowserRepositoryBuildCount> Builds { get; init; }
    public required long IndexingOff { get; init; }
    public required long Gone { get; init; }
}

public sealed record BrowserRepositoryBuildCount
{
    public required BrowserRepositoryBuildState State { get; init; }
    public required long Repositories { get; init; }
}

public sealed record BrowserRepositoryStatusCount
{
    public required BrowserRepositoryStatus Status { get; init; }
    public required long Repositories { get; init; }
}

public sealed record BrowserRepositoryDirectoryPage
{
    public required IReadOnlyList<BrowserRepositoryDirectoryEntry> Repositories { get; init; }
    public string? NextCursor { get; init; }
    /// <summary>Every repository the filters match, on all pages.</summary>
    public required long Total { get; init; }
}

/// <summary>
/// The repository a page address names, read as GET /repositories/{repositoryId} reads it, or the repositories an ambiguous name matches,
/// at most ten in name order. Canonical names can repeat when a repository was recreated on its forge under the same name.
/// </summary>
public sealed record BrowserRepositoryLookup
{
    public BrowserRepository? Repository { get; init; }
    public required IReadOnlyList<BrowserRepositoryName> Candidates { get; init; }
}

public sealed record BrowserRepositoryName
{
    public required string RepositoryId { get; init; }
    /// <summary>The canonical name.</summary>
    public required string Name { get; init; }
}

/// <summary>
/// NotPublished: the repository has no published build. NotFound: the published build's root has no README. Unreadable: the published build
/// cannot be read now, or it changed while the README was read.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserReadmeStatus>))]
public enum BrowserReadmeStatus { Found, NotPublished, NotFound, Unreadable }

/// <summary>The README of the repository's published build.</summary>
public sealed record BrowserRepositoryReadme
{
    public required BrowserReadmeStatus Status { get; init; }
    /// <summary>The published commit the README was read at; absent when nothing is published.</summary>
    public string? Revision { get; init; }
    /// <summary>The README when found; its path is the root entry's name.</summary>
    public BrowserSourceFile? File { get; init; }
}

/// <summary>A repository's catalogue entry with the revision that administration changes expect.</summary>
public sealed record BrowserRepository
{
    public required string RepositoryId { get; init; }
    public required BrowserForgeProvider Provider { get; init; }
    public required string ForgeOrigin { get; init; }
    public required string Name { get; init; }
    public required bool IndexingEnabled { get; init; }
    public required bool Archived { get; init; }
    public required bool Fork { get; init; }
    public required bool Public { get; init; }
    public required string Revision { get; init; }
    /// <summary>The repository's page on its forge; absent when the provider or origin has no known web view.</summary>
    public string? WebUrl { get; init; }
    public required BrowserRepositoryStatus Status { get; init; }
    public BrowserRepositoryBuild? Build { get; init; }
    public Guid? PublishedBuildId { get; init; }
    public string? PublishedCommit { get; init; }
    /// <summary>Committer date of the published commit.</summary>
    public DateTimeOffset? PublishedCommitDate { get; init; }
    /// <summary>The ref selector the published build was requested for.</summary>
    public string? PublishedRef { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }
    /// <summary>Forge web URL patterns for the repository's files; absent when the provider or origin has no known web view.</summary>
    public BrowserRepositoryFileWebUrl? FileWebUrl { get; init; }
    /// <summary>The caller's repository permissions on this repository.</summary>
    public required IReadOnlyList<string> Permissions { get; init; }
    /// <summary>The latest change check: when it ran, the commit it saw and its failure. Present only with the repository's IndexingRead.</summary>
    public DateTimeOffset? LastCheckedAt { get; init; }
    public string? LastSeenCommit { get; init; }
    public BrowserForgeErrorCategory? LastCheckFailure { get; init; }
    public DateTimeOffset? LastCheckFailedAt { get; init; }
    /// <summary>The current build failed at the latest commit seen; it is not retried until a new commit or a manual request.</summary>
    public required bool FailedAtLatestCommit { get; init; }
    /// <summary>Since when no connection finds the repository on its forge; its name and default scopes leave it out, its ID still works.</summary>
    public DateTimeOffset? GoneSince { get; init; }
}

/// <summary>
/// Forge web URL patterns: <c>{commit}</c> takes a full commit SHA, <c>{path}</c> the file path with each segment percent-escaped,
/// and <c>{start}</c> and <c>{end}</c> (Lines only) a 1-based inclusive line range.
/// </summary>
public sealed record BrowserRepositoryFileWebUrl
{
    public required string File { get; init; }
    public required string Lines { get; init; }
}

/// <summary>
/// Selects the connection's repositories, optionally under one owner or nested namespace, or (a list rule) exactly the pasted
/// repositories: up to 1000 lines such as owner/name, github.com/owner/name or an https URL on the connection's origin. Invalid lines
/// are rejected with their line numbers; Owner and Repositories are exclusive. Include and Exclude (up to 20 repository globs each:
/// whole name, case-insensitive, * any characters including /, ? one character) narrow a namespace rule and are empty for a list rule.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserDiscoveryRuleSave
{
    public required Guid ForgeConnectionId { get; init; }
    public required string Name { get; init; }
    public string? Owner { get; init; }
    public IReadOnlyList<string>? Repositories { get; init; }
    public IReadOnlyList<string>? Include { get; init; }
    public IReadOnlyList<string>? Exclude { get; init; }
    public bool IncludeArchived { get; init; }
    public bool Enabled { get; init; } = true;
    /// <summary>Repositories the rule links get their first index without a manual request, including those it already links.</summary>
    public bool IndexAutomatically { get; init; }
    public required string ExpectedRevision { get; init; }
}
public sealed record BrowserDiscoveryRule
{
    public required Guid RuleId { get; init; }
    public required string Revision { get; init; }
    public required Guid ForgeConnectionId { get; init; }
    public required string Name { get; init; }
    public string? Owner { get; init; }
    public required bool IncludeArchived { get; init; }
    public required bool Enabled { get; init; }
    /// <summary>The number of repositories a list rule names; null for a namespace rule.</summary>
    public int? ListedRepositories { get; init; }
    public required IReadOnlyList<string> Include { get; init; }
    public required IReadOnlyList<string> Exclude { get; init; }
    public required bool IndexAutomatically { get; init; }
    /// <summary>Linked repositories with indexing enabled that were never indexed; automatic indexing would index them.</summary>
    public required int NeverIndexedRepositories { get; init; }
}
public sealed record BrowserDiscoveryRules
{
    public required IReadOnlyList<BrowserDiscoveryRule> Rules { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserDiscoveryRuleDelete
{
    public required string ExpectedRevision { get; init; }
}
/// <summary>What deleting a rule removed. Repositories and their connection links remain.</summary>
public sealed record BrowserDiscoveryRuleDeleted
{
    public required int RemovedRunCount { get; init; }
    public required int RemovedLinkCount { get; init; }
}
/// <summary>The latest outcome of a list entry: Added and AlreadyPresent mean the rule links the repository; Excluded means archived
/// (unless included) or disabled; InvalidResponse means the forge's answer could not be read, so the repository's state is unknown.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserDiscoveryEntryOutcome>))]
public enum BrowserDiscoveryEntryOutcome { Added, AlreadyPresent, NotFound, NoAccess, Excluded, InvalidResponse }
public sealed record BrowserDiscoveryRuleEntry
{
    /// <summary>The full repository name parsed from the saved line.</summary>
    public required string Repository { get; init; }
    /// <summary>Null until a run checks the entry.</summary>
    public BrowserDiscoveryEntryOutcome? Outcome { get; init; }
    public string? RepositoryId { get; init; }
    public DateTimeOffset? CheckedAt { get; init; }
}
/// <summary>A list rule's repositories in saved order.</summary>
public sealed record BrowserDiscoveryRuleEntries
{
    public required IReadOnlyList<BrowserDiscoveryRuleEntry> Entries { get; init; }
}
/// <summary>An unsaved rule to preview against the connection's first provider page.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserDiscoveryRulePreviewRequest
{
    public required Guid ForgeConnectionId { get; init; }
    public string? Owner { get; init; }
    public bool IncludeArchived { get; init; }
    public IReadOnlyList<string>? Include { get; init; }
    public IReadOnlyList<string>? Exclude { get; init; }
}
public sealed record BrowserDiscoveredRepository
{
    public required string Name { get; init; }
    public required bool Archived { get; init; }
    public required bool Fork { get; init; }
    public required bool Public { get; init; }
}
/// <summary>The repositories the rule would select from the first provider page; More is true when the provider has further pages.</summary>
public sealed record BrowserDiscoveryRulePreview
{
    public required IReadOnlyList<BrowserDiscoveredRepository> Repositories { get; init; }
    public required bool More { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserIndexSettings
{
    public required IReadOnlyList<string> ExcludeOverrides { get; init; }
    public required IReadOnlyList<string> IncludeOverrides { get; init; }
    public required int MaxFileBytes { get; init; }
    public required int MaxPartitionBytes { get; init; }
    public required int IdentifierBudgetPerModule { get; init; }
    public required int ImportBudgetPerModule { get; init; }
    public required bool DependenciesEnabled { get; init; }
    public required bool IncludeDependencyFiles { get; init; }
}
public sealed record BrowserIndexConfiguration
{
    public required string RepositoryId { get; init; }
    public required string Revision { get; init; }
    /// <summary>HEAD, a full refs/heads/ or refs/tags/ name, or a full commit SHA.</summary>
    public required string RefSelector { get; init; }
    public required BrowserIndexSettings Settings { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserIndexConfigurationSave
{
    public required string ExpectedRevision { get; init; }
    public required string RefSelector { get; init; }
    public required BrowserIndexSettings Settings { get; init; }
}

/// <summary>Builds the repository at its configuration revision; repeating the idempotency key returns the same build.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserIndexBuildRequest
{
    public required string ExpectedConfigurationRevision { get; init; }
    public required Guid IdempotencyKey { get; init; }
}
[JsonConverter(typeof(JsonStringEnumConverter<BrowserIndexBuildStatus>))]
public enum BrowserIndexBuildStatus { Pending, Running, Accepted, Failed, Superseded, Unneeded }
public sealed record BrowserIndexBuild
{
    public required Guid BuildId { get; init; }
    public required string RepositoryId { get; init; }
    public required string ConfigurationRevision { get; init; }
    /// <summary>The full commit SHA the build indexes.</summary>
    public required string PinnedCommit { get; init; }
    public required BrowserIndexBuildStatus Status { get; init; }
    public required int CurrentAttemptNumber { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserBuildOrigin>))]
public enum BrowserBuildOrigin { Manual, AutomaticFirstBuild, ChangeCheck, InputsChanged }
/// <summary>
/// Why the last attempt of a failed build ended: the indexer's failure kind, an expired lease, output that failed validation, or the
/// forge refusing access to the repository.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserBuildFailureReason>))]
public enum BrowserBuildFailureReason { Fetch, Extraction, Storage, Cancelled, ResourceLimit, Internal, TimedOut, InvalidOutput, SourceAccess }
public sealed record BrowserBuildDiagnostic
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public string? Path { get; init; }
}
public sealed record BrowserIndexBuildEntry
{
    public required Guid BuildId { get; init; }
    public required BrowserBuildOrigin Origin { get; init; }
    /// <summary>The member of a manual build, the rule of an automatic first build, the connection of a change check.</summary>
    public Guid? RequestedBy { get; init; }
    public string? RequestedByName { get; init; }
    public Guid? RuleId { get; init; }
    public string? RuleName { get; init; }
    public Guid? ForgeConnectionId { get; init; }
    public string? ConnectionName { get; init; }
    public required string RefSelector { get; init; }
    /// <summary>The full commit SHA the build indexes.</summary>
    public required string PinnedCommit { get; init; }
    public required BrowserIndexBuildStatus Status { get; init; }
    /// <summary>True while the build is the repository's published build.</summary>
    public required bool Published { get; init; }
    public required DateTimeOffset RequestedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public long? ArtifactBytes { get; init; }
    public required int Attempts { get; init; }
    public BrowserBuildFailureReason? Failure { get; init; }
    /// <summary>The indexer's diagnostics of a failed build; empty without the repository's administration read.</summary>
    public required IReadOnlyList<BrowserBuildDiagnostic> Diagnostics { get; init; }
}
public sealed record BrowserIndexBuildPage
{
    public required IReadOnlyList<BrowserIndexBuildEntry> Builds { get; init; }
    public string? NextCursor { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserRepositoryIndexingSave
{
    public required string ExpectedRevision { get; init; }
    public required bool Enabled { get; init; }
}
public sealed record BrowserRepositoryIndexing
{
    public required bool IndexingEnabled { get; init; }
    public required string Revision { get; init; }
}
public sealed record BrowserRepositoryConnection
{
    public required Guid ForgeConnectionId { get; init; }
    public required string Name { get; init; }
    public required BrowserForgeProvider Provider { get; init; }
    public required bool Enabled { get; init; }
    /// <summary>The connection builds use: the first enabled one on the repository's forge, preferring connections that find the repository.</summary>
    public required bool UsedForBuilds { get; init; }
    /// <summary>Since when the forge answers through this connection that the repository is not found; absent while it is found.</summary>
    public DateTimeOffset? MissingSince { get; init; }
}
public sealed record BrowserRepositoryConnections
{
    public required IReadOnlyList<BrowserRepositoryConnection> Connections { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserRepositoryDeletion
{
    public required string ExpectedRevision { get; init; }
}
