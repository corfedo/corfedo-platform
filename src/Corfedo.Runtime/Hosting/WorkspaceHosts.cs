using System.Collections.Frozen;
using System.Threading.Channels;
using Corfedo.Contracts.Hosting;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Corfedo.Runtime.Hosting;

/// <summary>
/// The in-memory host → workspace mapping, built from tenant slugs and their permanent aliases and replaced in the background when
/// the change feed announces a tenant host change. Hosts resolve by exact, case-insensitive name; the port is not compared.
/// </summary>
public sealed partial class WorkspaceHosts(HostingOptions options, DbContextOptions<CorfedoDbContext> database, ILogger<WorkspaceHosts> logger)
    : BackgroundService, IChangeFeedSubscriber, IWorkspaceOrigins
{
    private sealed record Snapshot
    {
        public required IReadOnlyDictionary<string, Guid> Slugs { get; init; }
        public required IReadOnlyDictionary<Guid, string> Canonical { get; init; }
        public required IReadOnlyDictionary<Guid, string[]> Aliases { get; init; }
        public required IReadOnlyDictionary<Guid, WorkspaceOriginSet> OriginSets { get; init; }
        public Guid? DefaultTenant { get; init; }
    }

    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(1);
    private readonly SemaphoreSlim _reload = new(1);
    private Snapshot? _snapshot;

    public HostingOptions Options => options;

    /// <summary>The configured host a request names, or null for any other host.</summary>
    public RequestHost? Resolve(string host)
    {
        host = host.ToLowerInvariant();
        var snapshot = Volatile.Read(ref _snapshot);

        // A single-tenant installation serves its workspace on the public origin, or setup until the workspace exists.
        if (options.Mode == HostingMode.SingleTenant)
            return host != options.PublicOrigin!.IdnHost || snapshot is null ? null
                : snapshot.DefaultTenant is { } single
                    ? new()
                    {
                        Kind = RequestHostKind.Workspace,
                        Origin = options.PublicOrigin,
                        TenantId = single,
                        CanonicalOrigin = options.PublicOrigin
                    }
                    : new() { Kind = RequestHostKind.Setup, Origin = options.PublicOrigin };

        // A multi-tenant installation serves the finder and one host per workspace slug or alias.
        if (host == options.FinderOrigin!.IdnHost)
            return new() { Kind = RequestHostKind.Finder, Origin = options.FinderOrigin };
        if (snapshot is null || options.Label(host) is not { } label || !snapshot.Slugs.TryGetValue(label, out var tenant))
            return null;

        var canonical = snapshot.Canonical[tenant];
        return new()
        {
            Kind = label == canonical ? RequestHostKind.Workspace : RequestHostKind.Alias,
            Origin = options.WorkspaceOrigin(label),
            TenantId = tenant,
            CanonicalOrigin = options.WorkspaceOrigin(canonical)
        };
    }

    public Uri Origin(string slug) => options.WorkspaceOrigin(slug);

    public Uri? FinderOrigin => options.FinderOrigin;

    public Uri? Find(string slug) =>
        options.Mode == HostingMode.MultiTenant && Corfedo.Contracts.Access.TenantSlugs.IsWellFormed(slug)
            && Resolve(slug + "." + options.BaseDomain) is { IsWorkspace: true } host ? host.CanonicalOrigin : null;

    /// <summary>The workspace's canonical origin followed by its alias origins; empty for an unknown workspace.</summary>
    public IReadOnlyList<Uri> Origins(Guid tenant) => OriginSet(tenant)?.Origins ?? [];

    /// <summary>The workspace's origins with their issuer and resource identifiers, built when the mapping loads; null for an unknown workspace.</summary>
    public WorkspaceOriginSet? OriginSet(Guid tenant) =>
        Volatile.Read(ref _snapshot) is { } snapshot && snapshot.OriginSets.TryGetValue(tenant, out var set) ? set : null;

    public async Task ReloadAsync(CancellationToken cancellationToken)
    {
        await _reload.WaitAsync(cancellationToken);
        try
        {
            Volatile.Write(ref _snapshot, await LoadAsync(database, options, cancellationToken));
        }
        finally
        {
            _reload.Release();
        }
    }

    public IReadOnlySet<ChangeKind> Kinds { get; } = FrozenSet.Create(ChangeKind.TenantHost);

    public void Apply(ChangeFeedTick tick) => _wake.Writer.TryWrite(true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var _ in _wake.Reader.ReadAllAsync(stoppingToken))
            while (true)
            {
                try
                {
                    await ReloadAsync(stoppingToken);
                    break;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception error)
                {
                    // The previous mapping stays in use until a reload succeeds.
                    Log.ReloadFailed(logger, error.GetType().Name);
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                }
            }
    }

    /// <summary>
    /// Fails startup when the configuration disagrees with the installation or a stored slug or alias is reserved: an explicit DNS
    /// record for a reserved name would shadow that workspace host. The check runs once before the host starts, on one unpooled connection.
    /// </summary>
    public static async Task AssertConsistentAsync(DatabaseLogin login, HostingOptions options, CancellationToken cancellationToken)
    {
        await using var once = DatabasePools.Unpooled(login,
            configured => Corfedo.Data.DesignTime.ProductDatabaseOptions.ConnectionString(DatabasePools.Named(configured, "corfedo-startup")));
        await using var db = new CorfedoDbContext(Corfedo.Data.DesignTime.ProductDatabaseOptions.Create(once), new() { Kind = DatabaseAccessKind.Identity });
        var installation = await db.Installations.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);

        // Setup stores the hosting mode with the first workspace; until then any mode may serve setup.
        if (installation is { SingleTenant: { } single } && single != (options.Mode == HostingMode.SingleTenant))
            throw new InvalidOperationException("Hosting:Mode must match the installation's single-tenant setting.");

        if (options.Mode == HostingMode.MultiTenant)
        {
            var reserved = (await db.AcrossTenants(db.TenantSlugs).AsNoTracking().Select(x => x.Slug)
                .ToArrayAsync(cancellationToken)).Where(options.IsReserved).Order(StringComparer.Ordinal).ToArray();
            if (reserved.Length > 0)
                throw new InvalidOperationException($"Workspace slugs or aliases are reserved host names: {string.Join(", ", reserved)}.");
        }
    }

    private static async Task<Snapshot> LoadAsync(DbContextOptions<CorfedoDbContext> database, HostingOptions options, CancellationToken ct)
    {
        // The installation, workspaces and slugs are read in one snapshot.
        await using var db = new CorfedoDbContext(database, new() { Kind = DatabaseAccessKind.Identity });
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var installation = await db.Installations.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).AsNoTracking()
            .SingleOrDefaultAsync(ct);
        var tenants = await db.AcrossTenants(db.Tenants).AsNoTracking()
            .Select(x => new { x.TenantId, x.Slug }).ToArrayAsync(ct);
        var aliases = await db.AcrossTenants(db.TenantSlugs).AsNoTracking()
            .Select(x => new { x.Slug, x.TenantId }).ToArrayAsync(ct);
        await transaction.CommitAsync(ct);

        var canonical = tenants.ToDictionary(x => x.TenantId, x => x.Slug);
        var byTenant = aliases
            .GroupBy(x => x.TenantId)
            .ToDictionary(x => x.Key, x => x.Select(a => a.Slug).Order(StringComparer.Ordinal).ToArray());
        var defaultTenant = options.Mode == HostingMode.SingleTenant && installation is { SingleTenant: true } ? installation.DefaultTenantId : null;

        // Single-tenant: the public origin of the default workspace. Multi-tenant: each workspace's canonical origin, then its aliases.
        var originSets = options.Mode == HostingMode.SingleTenant
            ? defaultTenant is { } single ? new Dictionary<Guid, WorkspaceOriginSet> { [single] = new([options.PublicOrigin!]) } : []
            : canonical.ToDictionary(x => x.Key, x => new WorkspaceOriginSet(
            [
                options.WorkspaceOrigin(x.Value),
                .. (byTenant.GetValueOrDefault(x.Key) ?? []).Where(a => a != x.Value).Select(options.WorkspaceOrigin)
            ]));

        return new()
        {
            OriginSets = originSets,
            Canonical = canonical,
            // Aliases include each canonical slug.
            Slugs = aliases.Where(x => canonical.ContainsKey(x.TenantId)).ToDictionary(x => x.Slug, x => x.TenantId, StringComparer.Ordinal),
            Aliases = canonical.Keys.ToDictionary(x => x, x => byTenant.GetValueOrDefault(x) ?? []),
            DefaultTenant = defaultTenant
        };
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "Workspace host reload failed ({FailureType}); retrying.")]
        internal static partial void ReloadFailed(ILogger logger, string failureType);
    }
}

/// <summary>
/// A workspace's origins, canonical first, with the identifiers token validation and admission compare on every request: the issuer
/// strings (each origin with and without its trailing slash) and the API and MCP resources of every origin.
/// </summary>
public sealed class WorkspaceOriginSet
{
    public WorkspaceOriginSet(IReadOnlyList<Uri> origins)
    {
        Origins = origins;
        Issuers = origins.SelectMany(x => new[] { x.AbsoluteUri, x.AbsoluteUri.TrimEnd('/') }).ToArray();
        ApiResources = origins.Select(x => WorkspaceResources.Api(x).AbsoluteUri).ToFrozenSet(StringComparer.Ordinal);
        McpResources = origins.Select(x => WorkspaceResources.Mcp(x).AbsoluteUri).ToFrozenSet(StringComparer.Ordinal);
    }

    public IReadOnlyList<Uri> Origins { get; }
    public IReadOnlyList<string> Issuers { get; }
    public FrozenSet<string> ApiResources { get; }
    public FrozenSet<string> McpResources { get; }
}
