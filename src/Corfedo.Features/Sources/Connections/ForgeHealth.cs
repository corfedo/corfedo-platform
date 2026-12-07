using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Forge;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Sources.Connections;

/// <summary>Records forge call outcomes on a tracked connection. Health never changes the connection's revision.</summary>
public static class ForgeHealth
{
    // Categories of the latest call that need an administrator; others are transient and keep the connection healthy. Health is only
    // the latest outcome: the failed run or list entry keeps its category after a later call succeeds.
    private static readonly ForgeErrorCategory[] Attention =
        [ForgeErrorCategory.CredentialRejected, ForgeErrorCategory.CredentialExpired, ForgeErrorCategory.InsufficientAccess, ForgeErrorCategory.NotFound,
            ForgeErrorCategory.InvalidResponse];
    public static readonly TimeSpan ExpiryWarning = TimeSpan.FromDays(14);

    public static void Succeeded(ForgeConnection connection, DateTimeOffset now, ForgeCheck? check = null)
    {
        connection.LastCheckedAt = now;
        connection.LastSucceededAt = now;
        connection.LastErrorCategory = null;
        connection.LastErrorAt = null;
        if (check?.CredentialExpiresAt is { } expires) connection.CredentialExpiresAt = expires;
    }

    public static void Failed(ForgeConnection connection, ForgeErrorCategory category, DateTimeOffset now)
    {
        connection.LastCheckedAt = now;
        connection.LastErrorCategory = category;
        connection.LastErrorAt = now;
    }

    /// <summary>Records an outcome without loading the connection, for operations that hold it untracked.</summary>
    public static Task RecordAsync(CorfedoDbContext db, Guid connectionId, ForgeErrorCategory? failure, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var connection = db.ForgeConnections.Where(x => x.ForgeConnectionId == connectionId);
        return failure is { } category
            ? connection.ExecuteUpdateAsync(x => x.SetProperty(c => c.LastCheckedAt, now).SetProperty(c => c.LastErrorCategory, category)
                .SetProperty(c => c.LastErrorAt, now), cancellationToken)
            : connection.ExecuteUpdateAsync(x => x.SetProperty(c => c.LastCheckedAt, now).SetProperty(c => c.LastSucceededAt, now)
                .SetProperty(c => c.LastErrorCategory, (ForgeErrorCategory?)null).SetProperty(c => c.LastErrorAt, (DateTimeOffset?)null), cancellationToken);
    }

    /// <summary>The displayed state. An approaching expiry counts only for kinds whose stored credential expires.</summary>
    public static SourceHealth Health(ForgeConnection connection, DateTimeOffset now, ForgeCapabilities capabilities) =>
        !connection.Enabled ? SourceHealth.Disabled
        : connection.LastErrorCategory is { } category && Attention.Contains(category)
            || capabilities.HasFlag(ForgeCapabilities.ExpiringCredential) && connection.CredentialExpiresAt <= now + ExpiryWarning
            ? SourceHealth.NeedsAttention : SourceHealth.Healthy;
}

internal static class ForgeConnectionReads
{
    public static async Task<ForgeConnectionSnapshot[]> SnapshotsAsync(CorfedoDbContext db, ForgeAdapters adapters, ForgeSyncOptions sync,
        IReadOnlyList<ForgeConnection> connections, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var ids = connections.Select(x => x.ForgeConnectionId).ToArray();
        var counts = await db.RepositoryConnections.Where(x => ids.Contains(x.ForgeConnectionId)).GroupBy(x => x.ForgeConnectionId)
            .Select(x => new { Id = x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.Id, x => x.Count, cancellationToken);
        var discoveries = await (from run in db.DiscoveryRuns join rule in db.DiscoveryRules on new { run.TenantId, run.RuleId } equals new { rule.TenantId, rule.RuleId }
            where ids.Contains(rule.ForgeConnectionId) group run by rule.ForgeConnectionId into runs
            select new { Id = runs.Key, Last = runs.Max(x => x.StartedAt) }).ToDictionaryAsync(x => x.Id, x => x.Last, cancellationToken);
        var scopes = connections.Select(x => x.BudgetScope).Distinct().ToArray();
        // The provider limit is exhausted until the scope's hard block ends, or without one until the latest reset of an exhausted bucket.
        var limited = await db.ForgeThrottles.Where(x => scopes.Contains(x.BudgetScope) && (x.BlockedUntil > now || x.Remaining == 0 && x.ResetAt > now))
            .Select(x => new { x.BudgetScope, x.BlockedUntil, x.Remaining, x.ResetAt }).ToArrayAsync(cancellationToken);
        var blocked = limited.GroupBy(x => x.BudgetScope).ToDictionary(x => x.Key, x => x.Max(t => t.BlockedUntil > now ? t.BlockedUntil : null)
            ?? x.Max(t => t is { Remaining: 0 } && t.ResetAt > now ? t.ResetAt : null));
        var enabledRules = await db.DiscoveryRules.Where(x => ids.Contains(x.ForgeConnectionId) && x.Enabled).Select(x => x.ForgeConnectionId).Distinct()
            .ToArrayAsync(cancellationToken);
        return connections.Select(x => Snapshot(x, adapters, now, counts.GetValueOrDefault(x.ForgeConnectionId),
            discoveries.TryGetValue(x.ForgeConnectionId, out var last) ? last : null) with
        {
            ChangeCheckMinutes = x.ChangeCheckMinutes, DiscoveryMinutes = x.DiscoveryMinutes, LastChangeCheckAt = x.LastChangeCheckAt,
            MinimumChangeCheckMinutes = (int)sync.Minimums(x.Provider).ChangeCheck.TotalMinutes, MinimumDiscoveryMinutes = (int)sync.Minimums(x.Provider).Discovery.TotalMinutes,
            // A schedule that has never run is due at the next dispatch and reports no time.
            NextChangeCheckAt = x.ScheduledCheckAt is null ? null : ForgeSyncSchedule.NextCheck(x, now),
            NextDiscoveryAt = x.ScheduledDiscoveryAt is null || !enabledRules.Contains(x.ForgeConnectionId) ? null : ForgeSyncSchedule.NextDiscovery(x, now),
            RateLimitedUntil = blocked.GetValueOrDefault(x.BudgetScope)
        }).ToArray();
    }

    public static async Task<ForgeConnectionSnapshot> SnapshotAsync(CorfedoDbContext db, ForgeAdapters adapters, ForgeSyncOptions sync, ForgeConnection connection,
        DateTimeOffset now, CancellationToken cancellationToken) =>
        (await SnapshotsAsync(db, adapters, sync, [connection], now, cancellationToken))[0];

    public static async Task<ForgeConnection> ConnectionAsync(CorfedoDbContext db, Guid connectionId, CancellationToken cancellationToken) =>
        await db.ForgeConnections.SingleOrDefaultAsync(x => x.ForgeConnectionId == connectionId, cancellationToken)
        ?? throw new OperationFailure(FailureCode.PermissionDenied, "The forge connection is not available in this tenant.");

    private static ForgeConnectionSnapshot Snapshot(ForgeConnection connection, ForgeAdapters adapters, DateTimeOffset now, int repositories,
        DateTimeOffset? lastDiscovery) => new()
    {
        ForgeConnectionId = connection.ForgeConnectionId, Provider = SourceValues.Provider(connection.Provider),
        CredentialKind = SourceValues.Kind(connection.CredentialKind), Name = connection.Name, ForgeOrigin = connection.ForgeOrigin,
        Enabled = connection.Enabled, Revision = connection.Revision, Health = ForgeHealth.Health(connection, now, adapters.CapabilitiesOf(connection.CredentialKind)),
        LastCheckedAt = connection.LastCheckedAt, LastSucceededAt = connection.LastSucceededAt,
        LastErrorCategory = connection.LastErrorCategory is { } category ? SourceValues.Category(category) : null, LastErrorAt = connection.LastErrorAt,
        CredentialExpiresAt = connection.CredentialExpiresAt, CredentialRotatedAt = connection.CredentialRotatedAt,
        LiveSync = adapters.CapabilitiesOf(connection.CredentialKind).HasFlag(ForgeCapabilities.Webhooks) ? SourceLiveSync.NotConfigured : SourceLiveSync.Unsupported,
        RepositoryCount = repositories, LastDiscoveryAt = lastDiscovery, MinimumChangeCheckMinutes = 0, MinimumDiscoveryMinutes = 0
    };
}

/// <summary>When scheduled synchronization of an enabled connection is next due; null when it runs manually only.</summary>
public static class ForgeSyncSchedule
{
    public static DateTimeOffset? NextCheck(ForgeConnection connection, DateTimeOffset now) =>
        connection is { Enabled: true, ChangeCheckMinutes: { } minutes } ? Due(connection.ScheduledCheckAt, minutes, now) : null;
    public static DateTimeOffset? NextDiscovery(ForgeConnection connection, DateTimeOffset now) =>
        connection is { Enabled: true, DiscoveryMinutes: { } minutes } ? Due(connection.ScheduledDiscoveryAt, minutes, now) : null;
    private static DateTimeOffset Due(DateTimeOffset? last, int minutes, DateTimeOffset now) => last?.AddMinutes(minutes) ?? now;
}

/// <summary>Maps persisted forge values to their contract names; the enums declare the same members in the same order.</summary>
public static class SourceValues
{
    public static SourceProvider Provider(ForgeProvider value) => (SourceProvider)value;
    public static ForgeProvider Provider(SourceProvider value) => (ForgeProvider)value;
    public static SourceCredentialKind Kind(ForgeCredentialKind value) => (SourceCredentialKind)value;
    public static ForgeCredentialKind Kind(SourceCredentialKind value) => (ForgeCredentialKind)value;
    public static SourceErrorCategory Category(ForgeErrorCategory value) => (SourceErrorCategory)value;

    /// <summary>The current time at PostgreSQL's microsecond precision, so a snapshot returned by a write equals later reads.</summary>
    public static DateTimeOffset Now(TimeProvider time)
    {
        var now = time.GetUtcNow();
        return now.AddTicks(-(now.UtcTicks % TimeSpan.TicksPerMicrosecond));
    }

    public static ForgeCredential Credential(SourceCredentialInput input) => input switch
    {
        GitHubAppCredentialInput app => new GitHubAppCredential { AppId = app.AppId, InstallationId = app.InstallationId, PrivateKeyPem = app.PrivateKeyPem },
        GitHubTokenCredentialInput token => Checked(new GitHubTokenCredential { Token = token.Token }, x => x.Validate()),
        GitLabTokenCredentialInput token => Checked(new GitLabTokenCredential { Token = token.Token }, x => x.Validate()),
        GiteaTokenCredentialInput token => Checked(new GiteaTokenCredential { Username = token.Username, Token = token.Token }, x => x.Validate()),
        BitbucketCloudTokenCredentialInput token => Checked(new BitbucketCloudTokenCredential { Workspace = token.Workspace, Token = token.Token }, x => x.Validate()),
        AzureDevOpsTokenCredentialInput token => Checked(new AzureDevOpsTokenCredential { Organization = token.Organization, Token = token.Token }, x => x.Validate()),
        GerritTokenCredentialInput token => Checked(new GerritTokenCredential { Username = token.Username, Token = token.Token }, x => x.Validate()),
        _ => throw new OperationFailure(FailureCode.InvalidArgument, "This credential kind is not supported.")
    };

    private static T Checked<T>(T credential, Action<T> validate) where T : ForgeCredential
    {
        validate(credential);
        return credential;
    }
}
