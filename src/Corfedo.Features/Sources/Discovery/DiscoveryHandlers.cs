using System.Globalization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Repositories;
using Corfedo.Features.Repositories.Catalogue;
using Corfedo.Features.Sources.Forge;
using Microsoft.EntityFrameworkCore;
using Corfedo.Runtime.Scheduling.Events;

namespace Corfedo.Features.Sources.Discovery;

/// <summary>The lookup outcome of one list entry of the page, in entry order.</summary>
public sealed record DiscoveredEntry
{
    public ForgeRepository? Repository { get; init; }
    public ForgeErrorCategory? Failure { get; init; }
}

internal static class DiscoveryPages
{
    /// <summary>
    /// Accepts the run's next provider page under the tenant access lock: selected repositories are created or refreshed and linked
    /// to the connection and rule, list entries record their outcomes and the run advances. The caller checks authority and commits.
    /// </summary>
    public static async Task CommitPageAsync(CorfedoDbContext db, PlatformEvents events, DiscoveryRule rule, ForgeConnection connection, DiscoveryRun run,
        ForgeRepositoryPage page, IReadOnlyList<DiscoveredEntry>? entries, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var number = run.NextPage;
        if (page.Repositories.Count > 100 || page.NextCursor is { Length: > 4096 } || (rule.ListSize is null) != (entries is null))
            throw new OperationFailure(FailureCode.Unavailable, "The forge discovery page exceeds platform bounds.");
        var patterns = new DiscoveryPatterns(rule.Include, rule.Exclude);
        var selected = page.Repositories.Where(x => Selects(x, rule.Owner, rule.IncludeArchived, patterns)).ToArray();
        var externalIds = selected.Select(x => x.ExternalRepositoryId).ToArray();
        var repositories = (await RepositoryLock.AcquireForgePageAsync(db, rule.TenantId, connection.Provider, connection.ForgeOrigin, externalIds, cancellationToken))
            .ToDictionary(x => x.ExternalRepositoryId, StringComparer.Ordinal);
        var added = new List<Repository>();
        var accepted = new List<Repository>();
        var refreshed = new List<(Repository, RepositoryCatalogueChanges)>();
        foreach (var item in selected)
        {
            var externalId = item.ExternalRepositoryId;
            if (!repositories.TryGetValue(externalId, out var repository))
            {
                repository = new() { TenantId = rule.TenantId, Provider = connection.Provider,
                    ForgeOrigin = connection.ForgeOrigin,
                    ExternalRepositoryId = externalId,
                    ExternalGlobalId = item.ExternalGlobalId,
                    CurrentName = item.Name,
                    CloneUrl = item.CloneUrl,
                    Archived = item.Archived, Fork = item.Fork, Visibility = item.Visibility };
                db.Repositories.Add(repository);
                added.Add(repository);
            }
            else
            {
                if (repository.Lifecycle != RepositoryLifecycle.Active) continue;
                if (repository.CurrentName != item.Name || repository.CloneUrl != item.CloneUrl || repository.Archived != item.Archived
                    || repository.Fork != item.Fork || repository.Visibility != item.Visibility)
                {
                    var before = RepositoryCatalogue.Entry.Of(repository);
                    repository.CurrentName = item.Name;
                    repository.CloneUrl = item.CloneUrl;
                    repository.Archived = item.Archived;
                    repository.Fork = item.Fork;
                    repository.Visibility = item.Visibility;
                    repository.Revision = checked(repository.Revision + 1);
                    refreshed.Add((repository, before.Changes(RepositoryCatalogue.Entry.Of(repository))));
                }
                repository.ExternalGlobalId = item.ExternalGlobalId;
            }
            accepted.Add(repository);
        }
        // Generated identities are needed for dependent rows and catalogue changes; both saves share this transaction.
        await db.SaveChangesAsync(cancellationToken);
        await RepositoryCatalogue.RepositoriesChangedAsync(db, events, rule.TenantId, added.Select(x => (x.RepositoryId, RepositoryCatalogueChanges.Added))
            .Concat(refreshed.Select(x => (x.Item1.RepositoryId, x.Item2))), cancellationToken);
        foreach (var repository in added)
        {
            var defaults = DefaultSettings();
            db.RepositoryIndexConfigurations.Add(new() { TenantId = repository.TenantId, RepositoryId = repository.RepositoryId,
                RefSelector = "HEAD", Settings = IndexConfigurationValues.Store(defaults), SettingsHash = BuildInputs.Settings(defaults) });
        }
        var ids = accepted.Select(x => x.RepositoryId).ToArray();
        var connections = await db.RepositoryConnections.Where(x => x.ForgeConnectionId == connection.ForgeConnectionId && ids.Contains(x.RepositoryId))
            .ToDictionaryAsync(x => x.RepositoryId, cancellationToken);
        var links = await db.DiscoveryLinks.Where(x => x.RuleId == rule.RuleId && ids.Contains(x.RepositoryId)).ToDictionaryAsync(x => x.RepositoryId, cancellationToken);
        var linked = new HashSet<long>();
        foreach (var repository in accepted)
        {
            if (connections.TryGetValue(repository.RepositoryId, out var existing)) RepositoryForgePresence.Listed(existing);
            else db.RepositoryConnections.Add(new() { TenantId = repository.TenantId, RepositoryId = repository.RepositoryId, ForgeConnectionId = connection.ForgeConnectionId });
            if (links.TryGetValue(repository.RepositoryId, out var link)) link.LastSeenRunId = run.RunId;
            else
            {
                db.DiscoveryLinks.Add(new() { TenantId = repository.TenantId, RuleId = rule.RuleId, RepositoryId = repository.RepositoryId, LastSeenRunId = run.RunId });
                run.RepositoriesAdded++;
                linked.Add(repository.RepositoryId);
            }
        }
        if (entries is not null)
            run.RepositoriesUnavailable += await RecordEntriesAsync(db, rule, run, entries, accepted, linked, now, cancellationToken);
        run.NextPage = checked(number + 1);
        run.RepositoriesSeen += page.Repositories.Count;
        run.RepositoriesSelected += accepted.Count;
        run.ProviderCursor = page.NextCursor;
        run.FailureCategory = null;
        run.FailedAt = null;
        run.State = page.NextCursor is null ? DiscoveryState.Completed : number == 1000 ? DiscoveryState.LimitReached : DiscoveryState.Active;
        if (run.State != DiscoveryState.Active)
        {
            run.CompletedAt = now;
            // Links not seen by a complete run are reported, never removed; a page-limited run did not see everything. A list entry whose
            // response could not be read may be any one of the unseen links, so each such entry lowers the count by one.
            if (run.State == DiscoveryState.Completed)
            {
                await db.SaveChangesAsync(cancellationToken);
                var unseen = await db.DiscoveryLinks.CountAsync(x => x.RuleId == rule.RuleId && x.LastSeenRunId != run.RunId, cancellationToken);
                var unknown = rule.ListSize is null ? 0
                    : await db.DiscoveryRuleEntries.CountAsync(x => x.RuleId == rule.RuleId && x.Outcome == DiscoveryEntryResult.InvalidResponse, cancellationToken);
                run.RepositoriesNoLongerMatched = Math.Max(0, unseen - unknown);
            }
        }
        await db.SaveChangesAsync(cancellationToken);
        await RepositoryForgePresence.UpdateAsync(db, events, rule.TenantId, ids, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    // List entries looked up per page; each is one forge request, made with bounded parallelism within the operation budget.
    public const int EntriesPerPage = 20;

    public static int EntryPosition(string? cursor) => cursor is null ? 0
        : int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var position) && position is >= 0 and < SaveDiscoveryRuleRequest.MaximumListedRepositories
            ? position : throw new OperationFailure(FailureCode.Conflict, "The discovery run position is invalid.");

    /// <summary>Records each entry's outcome on the page and returns how many were not selected.</summary>
    public static async Task<int> RecordEntriesAsync(CorfedoDbContext db, DiscoveryRule rule, DiscoveryRun run, IReadOnlyList<DiscoveredEntry> results,
        IReadOnlyList<Repository> accepted, HashSet<long> linked, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var start = EntryPosition(run.ProviderCursor);
        var entries = await db.DiscoveryRuleEntries.Where(x => x.RuleId == rule.RuleId && x.Position >= start).OrderBy(x => x.Position)
            .Take(results.Count).ToArrayAsync(cancellationToken);
        if (entries.Length != results.Count) throw new OperationFailure(FailureCode.Conflict, "The discovery rule entries changed.");
        var byExternalId = accepted.ToDictionary(x => x.ExternalRepositoryId, StringComparer.Ordinal);
        var unavailable = 0;
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            var result = results[index];
            var repository = result.Repository is { } found ? byExternalId.GetValueOrDefault(found.ExternalRepositoryId) : null;
            entry.RepositoryId = repository?.RepositoryId;
            entry.CheckedAt = now;
            entry.Outcome = repository is not null ? linked.Contains(repository.RepositoryId) ? DiscoveryEntryResult.Added : DiscoveryEntryResult.AlreadyPresent
                : result.Repository is not null ? DiscoveryEntryResult.Excluded
                : result.Failure switch
                {
                    ForgeErrorCategory.InsufficientAccess => DiscoveryEntryResult.NoAccess,
                    ForgeErrorCategory.InvalidResponse => DiscoveryEntryResult.InvalidResponse,
                    ForgeErrorCategory.NotFound => DiscoveryEntryResult.NotFound,
                    _ => throw new InvalidOperationException("A list entry lookup failed with a category that is not about its repository.")
                };
            if (repository is null) unavailable++;
        }
        return unavailable;
    }

    public static bool Selects(ForgeRepository repository, string? owner, bool includeArchived, DiscoveryPatterns patterns) => !repository.Disabled
        && (!repository.Archived || includeArchived) && (owner is null || repository.Name.StartsWith(owner + "/", StringComparison.OrdinalIgnoreCase))
        && patterns.Matches(repository.Name);
    /// <summary>A discovered repository's settings: no overrides; the platform build policy supplies the default patterns.</summary>
    public static RepositoryIndexSettings DefaultSettings() => new RepositoryIndexSettings().Canonicalize();
}
