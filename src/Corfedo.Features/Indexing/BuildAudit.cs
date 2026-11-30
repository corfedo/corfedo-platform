using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Runtime.Audit;

namespace Corfedo.Features.Indexing;

/// <summary>Build lifecycle audit: automated transitions are the system actor's, with the build's repository and requester as references.</summary>
internal static class BuildAudit
{
    /// <summary>
    /// What requested the build: the member of a manual request, the rule of a first build or the connection of a change check. A rebuild
    /// after the build inputs changed has no requester.
    /// </summary>
    public static AuditEntry WithRequester(this AuditEntry entry, IndexBuild build) => build.Origin switch
    {
        IndexBuildOrigin.Manual => entry.With(AuditReferenceRole.Requester, AuditRef.Actor(build.RequestedBy!.Value)),
        IndexBuildOrigin.AutomaticFirstBuild => entry.With(AuditReferenceRole.Requester, AuditRef.DiscoveryRule(build.DiscoveryRuleId!.Value, null)),
        IndexBuildOrigin.ChangeCheck => entry.With(AuditReferenceRole.Requester, AuditRef.ForgeConnection(build.ForgeConnectionId!.Value, null)),
        IndexBuildOrigin.InputsChanged => entry,
        _ => throw new ArgumentOutOfRangeException(nameof(build), build.Origin, "Unknown build origin.")
    };

    /// <summary>The build's repository, labelled with its current name; omitted when the repository row is gone.</summary>
    public static AuditEntry WithRepository(this AuditEntry entry, Repository? repository) => repository is null ? entry
        : entry.With(AuditReferenceRole.Repository, AuditRef.Repository(repository.RepositoryId, repository.CurrentName));

    public static AuditEntry Attempt(AuditAction<BuildAttemptDetail> action, IndexBuild build, Repository? repository, int attempt, DateTimeOffset at) =>
        Entry(action, build, repository, new() { Attempt = attempt, Commit = build.PinnedCommit }, at);

    public static AuditEntry Entry<TDetail>(AuditAction<TDetail> action, IndexBuild build, Repository? repository, TDetail detail, DateTimeOffset at)
        where TDetail : class =>
        action.For(AuditRef.Build(build.BuildId), detail).WithRepository(repository).WithRequester(build).WithTime(at);

    /// <summary>A transition an engine node's request made; the node is referenced.</summary>
    public static async Task AppendEngineAsync(CorfedoDbContext db, AuditLog audit, IndexBuild build, string node, AuditEntry entry,
        CancellationToken cancellationToken) =>
        audit.Append(db, AuditSource.Engine(await audit.SystemActorAsync(db, cancellationToken), build.TenantId),
            entry.With(AuditReferenceRole.Node, AuditRef.Node(node)));

    /// <summary>A transition background work made.</summary>
    public static async Task AppendWorkerAsync(CorfedoDbContext db, AuditLog audit, string job, Guid tenant, AuditEntry entry,
        CancellationToken cancellationToken) =>
        audit.Append(db, AuditSource.Worker(await audit.SystemActorAsync(db, cancellationToken), job, tenant), entry);
}
