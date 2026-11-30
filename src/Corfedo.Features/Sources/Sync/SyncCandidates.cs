using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Sources.Sync;

/// <summary>A repository a change check covers, with the inputs it was selected with.</summary>
internal sealed record SyncCandidate
{
    public required long RepositoryId { get; init; }
    public required string ExternalRepositoryId { get; init; }
    public string? ExternalGlobalId { get; init; }
    public required string Name { get; init; }
    public required RepositoryVisibility Visibility { get; init; }
    public required long DesiredGeneration { get; init; }
    public required long ConfigurationRevision { get; init; }
    public required byte[] SettingsHash { get; init; }
    public required string RefSelector { get; init; }
    /// <summary>For a repository that was never built, the rule whose automatic indexing gives it its first build.</summary>
    public Guid? FirstBuildRuleId { get; init; }
}

/// <summary>
/// Which repositories a connection's change checks cover: active repositories with indexing enabled whose first eligible connection is this
/// one (the connection a build would use: links that found the repository missing last, then by priority), and either a previous build
/// request or an enabled rule of the connection with automatic indexing whose latest finished run saw the repository.
/// </summary>
internal static class SyncCandidates
{
    public static IQueryable<SyncCandidate> Query(CorfedoDbContext db, Guid connectionId, long after = 0) =>
        from repository in db.Repositories
        join configuration in db.RepositoryIndexConfigurations on new { repository.TenantId, repository.RepositoryId }
            equals new { configuration.TenantId, configuration.RepositoryId }
        where repository.Lifecycle == RepositoryLifecycle.Active && repository.IndexingEnabled && repository.RepositoryId > after
            && (from link in db.RepositoryConnections
                join connection in db.ForgeConnections on new { link.TenantId, link.ForgeConnectionId } equals new { connection.TenantId, connection.ForgeConnectionId }
                where link.RepositoryId == repository.RepositoryId && link.Eligible && connection.Enabled
                    && connection.Provider == repository.Provider && connection.ForgeOrigin == repository.ForgeOrigin
                orderby link.MissingSince != null, link.Priority, connection.ForgeConnectionId
                select connection.ForgeConnectionId).FirstOrDefault() == connectionId
        let rule = repository.DesiredGeneration > 0 ? null
            : (from rule in db.DiscoveryRules
               where rule.ForgeConnectionId == connectionId && rule.Enabled && rule.IndexAutomatically
                   && db.DiscoveryLinks.Any(link => link.RuleId == rule.RuleId && link.RepositoryId == repository.RepositoryId
                       && link.LastSeenRunId == db.DiscoveryRuns.Where(run => run.RuleId == rule.RuleId
                               && (run.State == DiscoveryState.Completed || run.State == DiscoveryState.LimitReached))
                           .OrderByDescending(run => run.CompletedAt).ThenByDescending(run => run.RunId).Select(run => run.RunId).FirstOrDefault())
               orderby rule.RuleId
               select (Guid?)rule.RuleId).FirstOrDefault()
        where repository.DesiredGeneration > 0 || rule != null
        orderby repository.RepositoryId
        select new SyncCandidate { RepositoryId = repository.RepositoryId, ExternalRepositoryId = repository.ExternalRepositoryId,
            ExternalGlobalId = repository.ExternalGlobalId, Name = repository.CurrentName, Visibility = repository.Visibility,
            DesiredGeneration = repository.DesiredGeneration, ConfigurationRevision = configuration.Revision, SettingsHash = configuration.SettingsHash,
            RefSelector = configuration.RefSelector, FirstBuildRuleId = rule };

    /// <summary>Repositories a rule would give their first build: linked by its latest finished run, never requested, checked through its
    /// connection.</summary>
    public static Task<int> NeverIndexedAsync(CorfedoDbContext db, DiscoveryRule rule, CancellationToken cancellationToken) =>
        (from link in db.DiscoveryLinks
         join repository in db.Repositories on new { link.TenantId, link.RepositoryId } equals new { repository.TenantId, repository.RepositoryId }
         where link.RuleId == rule.RuleId && repository.Lifecycle == RepositoryLifecycle.Active && repository.IndexingEnabled && repository.DesiredGeneration == 0
             && link.LastSeenRunId == db.DiscoveryRuns.Where(run => run.RuleId == rule.RuleId
                     && (run.State == DiscoveryState.Completed || run.State == DiscoveryState.LimitReached))
                 .OrderByDescending(run => run.CompletedAt).ThenByDescending(run => run.RunId).Select(run => run.RunId).FirstOrDefault()
             && (from other in db.RepositoryConnections
                 join connection in db.ForgeConnections on new { other.TenantId, other.ForgeConnectionId } equals new { connection.TenantId, connection.ForgeConnectionId }
                 where other.RepositoryId == repository.RepositoryId && other.Eligible && connection.Enabled
                     && connection.Provider == repository.Provider && connection.ForgeOrigin == repository.ForgeOrigin
                 orderby other.MissingSince != null, other.Priority, connection.ForgeConnectionId
                 select connection.ForgeConnectionId).FirstOrDefault() == rule.ForgeConnectionId
         select link).CountAsync(cancellationToken);
}
