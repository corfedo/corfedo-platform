using Corfedo.Data.Entities.Catalog;

namespace Corfedo.Data.Entities.Indexing;

// Superseded: newer work replaced the build. Unneeded: the serving build already has its commit and inputs, so it was dropped; the
// repository's desired generation may rest on it.
public enum IndexBuildState { Pending, Running, Accepted, Failed, Superseded, Unneeded }
/// <summary>
/// What requested a build: a member (Index now, Reindex now), a rule's first build of a linked repository, a change check, or the rebuild
/// reconciler after the build inputs changed at the same commit.
/// </summary>
public enum IndexBuildOrigin { Manual, AutomaticFirstBuild, ChangeCheck, InputsChanged }
public sealed class IndexBuild
{
    public Guid BuildId { get; set; }
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public long Generation { get; set; }
    public Guid RequestIdempotencyKey { get; set; }
    public IndexBuildOrigin Origin { get; set; }
    // The requesting member of a manual build; the rule of an automatic first build; the connection of a change check.
    public Guid? RequestedBy { get; set; }
    public Guid? DiscoveryRuleId { get; set; }
    public Guid? ForgeConnectionId { get; set; }
    public long ConfigurationRevision { get; set; }
    public string RefSelector { get; set; } = "";
    public CapturedIndexingSettings CapturedSettings { get; set; } = new();
    // The build inputs per scope, compared with the current ones: repository settings, effective workspace values, platform build
    // policy with its revision, and the engine target: the artifact format and output revision the platform targets. Builds made before
    // output revisions were recorded have revision 0.
    public byte[] SettingsHash { get; set; } = [];
    public byte[] WorkspaceInputsHash { get; set; } = [];
    public byte[] PolicyHash { get; set; } = [];
    public int PolicyRevision { get; set; }
    public int ArtifactFormat { get; set; }
    public int OutputRevision { get; set; }
    // The repository's name when the build was requested, sent to the indexer for the shard's module records; compared with the
    // repository's current name like the other inputs, so a rename rebuilds.
    public string RepositoryName { get; set; } = "";
    public string PinnedCommit { get; set; } = "";
    public IndexBuildState State { get; set; }
    // The build lease's epoch (BuildLeases): every claim increments it and numbers its attempt, so attempt fences are never reused.
    public long CurrentAttemptNumber { get; set; }
    // Attempts counted against the attempt limit, each once: an assignment, a clone-access failure other than a rate limit, or a
    // reservation that expired unassigned. A rate-limited reservation is numbered but not counted.
    public int AttemptsUsed { get; set; }
    public byte[]? AcceptedManifestHash { get; set; }
    // Committer date of PinnedCommit, from the accepted manifest; set exactly when AcceptedManifestHash is.
    public DateTimeOffset? CommittedAt { get; set; }
    // When a pending build may be claimed; null while it waits for nothing. Corfedo Work owns it with the build lease's other fields.
    public DateTimeOffset? DueAt { get; set; }
    // When the indexer's lease ends unless renewed; written by Corfedo Work.
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
}
