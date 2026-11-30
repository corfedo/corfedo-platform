using Corfedo.Features.Search.State;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Scope;

namespace Corfedo.Features.Search.Reads;

public sealed record PrepareCodeRead
{
    // Explicit IDs are strict read identities; search selectors intersect permissions, and omitted selectors mean all authorized repositories.
    public IReadOnlyList<long>? RepositoryIds { get; init; }
    public IReadOnlyList<RepositorySelector>? Selectors { get; init; }
    public SearchScope? Scope { get; init; }
    public IReadOnlyList<ScopeClause>? Qualifiers { get; init; }
    // One repository by identifier or name and optional revision; the read is pinned to the resolved build.
    public CodeRepositoryAddress? Address { get; init; }
    // A continuation's build, which replaces revision resolution for Address.
    internal Guid? ContinuedBuild { get; init; }
}
public sealed record PreparedCodeRead
{
    public required Guid ContinuityId { get; init; }
    public required PermissionCacheKey Authority { get; init; }
    public required long RoutingRevision { get; init; }
    public required IReadOnlyList<RepositoryReadRoute> Repositories { get; init; }
    public DateTimeOffset AdmittedAt { get; init; }
    public int RetentionSeconds { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public bool ScopeReduced { get; init; }
    public SelectedSearchScope? Selection { get; init; }
    // Set for addressed reads.
    public ResolvedCodeAddress? Address { get; init; }
    // Canonical names of the selected repositories.
    public IReadOnlyDictionary<long, string> Names() => Address is { } address
        ? new Dictionary<long, string> { [address.RepositoryId] = address.Repository }
        : Selection!.View.Included.ToDictionary(x => x.RepositoryId, x => RepositoryScopeResolution.CanonicalName(x.ForgeOrigin, x.Name));
    // Continuation pages omit the resolved scope from the application response.
    internal bool IsContinuation { get; init; }
    // Internal qualification accompanies the authorized projection; it contains neither other repositories nor credentials.
    internal TenantRoutingKey? RoutingAuthority { get; init; }
    internal IReadOnlyDictionary<string, NodeAuthority> NodeQualifications { get; init; } = new Dictionary<string, NodeAuthority>();
}
public sealed record RepositoryReadRoute
{
    public required long RepositoryId { get; init; }
    public Guid? BuildId { get; init; }
    // The build's full commit SHA.
    public string? Revision { get; init; }
    public required IReadOnlyList<ShardReadPin> Shards { get; init; }
    public EngineReadNode? Node { get; init; }
    public bool IndexingEnabled { get; init; }
    public DateTimeOffset? RetainUntil { get; init; }
    public IReadOnlyList<RepositoryReadReplica> Replicas { get; init; } = [];
}
public sealed record RepositoryReadReplica
{
    public required EngineReadNode Node { get; init; }
    public required IReadOnlyList<ShardReadPin> Shards { get; init; }
}
public sealed record ShardReadPin
{
    public required Guid ArtifactId { get; init; }
    public required int Attempt { get; init; }
    public required string Commit { get; init; }
    public required int Ordinal { get; init; }
    public required int PartitionCount { get; init; }
    public required long AssignmentRevision { get; init; }
}
public sealed partial class CodeReads(ReadAuthority reader,
    RoutingStore routing, NodeStore nodes, Corfedo.Runtime.Execution.InvocationContext invocation, IProjectionQualifierResolver projections)
{
    public async ValueTask<PreparedCodeRead> PrepareAsync(PrepareCodeRead request, CancellationToken ct = default)
    {
        var authority = invocation.Authority;
        var modes = (request.RepositoryIds is null ? 0 : 1) + (request.Selectors is null ? 0 : 1) + (request.Address is null ? 0 : 1)
            + (request.Scope is null && request.Qualifiers is null ? 0 : 1);
        if (modes > 1 || request.Selectors is not null && request.Qualifiers is not null)
            throw new OperationFailure(FailureCode.InvalidArgument, "Use either strict repository IDs, search selectors, typed search scope or one repository address.");
        var strict = request.RepositoryIds is null ? null : ReadScopeValidation.Repositories(request.RepositoryIds);
        var revision = CodeAddressing.Revision(request.Address?.Revision);
        var (admission, permitted) = await reader.ReadPermittedAsync(ct);
        var addressed = request.Address is null ? null : CodeAddressing.Repository(permitted.Names, request.Address.Repository, request.Address.RepositoryId);
        var captured = routing.Capture(admission.Caller.TenantId);
        var selection = strict is null && addressed is null ? SearchScopeResolution.Resolve(permitted,
            request.Scope ?? new() { Repositories = request.Selectors }, request.Qualifiers,
            await projections.ResolveAsync(ScopeClause.Leaves(request.Qualifiers ?? []), permitted.RepositoryIds, captured.ServingBuild, ct)) : null;
        var ids = strict ?? (addressed is null ? selection!.View.Included.Select(x => x.RepositoryId).ToArray() : [addressed.RepositoryId]);
        ReadScopeValidation.RequireAllowed(permitted.RepositoryIds, ids);
        var currentNodes = admission.Nodes.ToDictionary(x => x.NodeId, StringComparer.Ordinal);
        var now = admission.Now;
        ResolvedCodeAddress? address = null;
        Dictionary<long, Guid?>? selectedPins = null;
        if (addressed is not null)
        {
            captured.Repositories.TryGetValue(addressed.RepositoryId, out var publication);
            (var build, address) = CodeAddressing.Build(addressed, publication, revision, request.ContinuedBuild, now);
            selectedPins = new() { [addressed.RepositoryId] = build };
        }
        var routes = ReadRoutes.Project(ids, selectedPins, permitted.Names, captured, currentNodes, now, now);
        var caller = admission.Caller;
        return new() { ContinuityId = authority.ContinuityId,
            Authority = new() { TenantId = caller.TenantId, ActorId = caller.ActorId,
                TenantAccessRevision = caller.AccessRevision, ActorSecurityRevision = caller.SecurityRevision,
                CatalogueRevision = captured.Key.CatalogueRevision }, RoutingRevision = captured.Key.RoutingRevision, RoutingAuthority = captured.Key,
            NodeQualifications = ReadRoutes.Qualifications(routes, captured.Nodes),
            AdmittedAt = admission.Now, RetentionSeconds = admission.RetentionSeconds,
            ExpiresAt = ReadRoutes.Expiry(admission.Now.AddSeconds(admission.RetentionSeconds), routes), Repositories = routes, Selection = selection,
            Address = address };
    }
}

internal static class ReadRoutes
{
    // Node freshness is judged now. A retained build resolves for a read admitted before its retention ended: confirmation runs
    // within the read's deadline, and the build's placements stay that long after RetainUntil (RepositoryPlacementPlan.RetentionEnd).
    public static IReadOnlyList<RepositoryReadRoute> Project(long[] ids, IReadOnlyDictionary<long, Guid?>? selectedPins,
        IReadOnlyList<AuthorizedRepositoryName> names, RoutingView captured,
        IReadOnlyDictionary<string, NodeAuthority> currentNodes, DateTimeOffset now, DateTimeOffset admittedAt)
    {
        var selectedIds = ids.ToHashSet();
        var selectedNames = names.Where(x => selectedIds.Contains(x.RepositoryId)).ToDictionary(x => x.RepositoryId);
        long preparedBytes = ids.Length * 512L;
        var nodes = new Dictionary<string, EngineReadNode>(StringComparer.Ordinal);
        var routes = new List<RepositoryReadRoute>(ids.Length);
        foreach (var id in ids)
        {
            captured.Repositories.TryGetValue(id, out var publication);
            // A null captured pin stays unavailable even if an initial publication appears before confirmation.
            var buildId = selectedPins is null ? publication?.Serving?.BuildId : selectedPins.GetValueOrDefault(id);
            var retained = buildId is not null && buildId == publication?.Retained?.BuildId;
            var build = buildId == publication?.Serving?.BuildId ? publication?.Serving
                : retained && publication?.RetainUntil > admittedAt ? publication.Retained : null;
            var replicas = new List<RepositoryReadReplica>();
            foreach (var replica in build?.Replicas ?? [])
            {
                if (!currentNodes.TryGetValue(replica.Node.NodeId, out var current)
                    || !RoutingView.SameQualification(replica.Qualification, current) || !current.Routable) continue;
                // Copy one immutable node per request; sharing it across repositories retains no tenant snapshot.
                // Charge replica/shard arrays separately and reserve before materializing either kind of copy.
                var shared = nodes.TryGetValue(replica.Node.NodeId, out var node);
                preparedBytes += (shared ? 0 : 8192) + 96 + replica.Shards.Count * 256L;
                if (preparedBytes > 16L * 1024 * 1024) throw new OperationFailure(FailureCode.ResourceExhausted, "The requested build snapshot exceeds its memory limit.");
                if (!shared) nodes.Add(replica.Node.NodeId, node = replica.Node with { });
                replicas.Add(new() { Node = node!, Shards = Array.AsReadOnly(replica.Shards.Select(x => x with { }).ToArray()) });
            }
            var name = selectedNames.GetValueOrDefault(id);
            if (name is null) throw new OperationFailure(FailureCode.PermissionDenied, "Current repository access is required.");
            routes.Add(new() { RepositoryId = id, BuildId = buildId, Revision = build?.Commit, IndexingEnabled = name?.IndexingEnabled ?? false,
                RetainUntil = retained ? publication?.RetainUntil : null, Replicas = Array.AsReadOnly(replicas.ToArray()),
                Node = replicas.FirstOrDefault()?.Node, Shards = replicas.FirstOrDefault()?.Shards ?? [] });
        }
        return Array.AsReadOnly(routes.ToArray());
    }

    public static IReadOnlyDictionary<string, NodeAuthority> Qualifications(IReadOnlyList<RepositoryReadRoute> routes,
        IReadOnlyDictionary<string, NodeAuthority> nodes) => new System.Collections.ObjectModel.ReadOnlyDictionary<string, NodeAuthority>(
            routes.SelectMany(x => x.Replicas).Select(x => x.Node.NodeId).Distinct(StringComparer.Ordinal).ToDictionary(x => x, x => nodes[x] with { }, StringComparer.Ordinal));

    public static DateTimeOffset Expiry(DateTimeOffset expiry, IReadOnlyList<RepositoryReadRoute> routes) =>
        routes.Where(x => x.RetainUntil is not null).Select(x => x.RetainUntil!.Value).Append(expiry).Min();
}

internal static class ReadScopeValidation
{
    public static long[] Repositories(IReadOnlyList<long> repositories)
    {
        if (repositories is null || repositories.Count == 0) throw new OperationFailure(FailureCode.PermissionDenied, "An explicit authorized repository scope is required.");
        if (repositories.Count > RepositoryScopeResolution.MaximumRepositories)
            throw new OperationFailure(FailureCode.InvalidArgument, "Specify 1–10000 distinct positive repository identifiers.");
        var ids = repositories.Order().ToArray();
        if (ids.Any(x => x <= 0) || ids.Distinct().Count() != ids.Length)
            throw new OperationFailure(FailureCode.InvalidArgument, "Specify 1–10000 distinct positive repository identifiers.");
        return ids;
    }
    public static void RequireAllowed(IReadOnlyList<long> permitted, long[] ids)
    {
        foreach (var id in ids)
            if (!Contains(permitted, id)) throw new OperationFailure(FailureCode.PermissionDenied, "Current access to every requested repository is required.");
    }
    public static bool Contains(IReadOnlyList<long> permitted, long id)
    {
        var low = 0;
        var high = permitted.Count - 1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            if (permitted[middle] == id) return true;
            if (permitted[middle] < id) low = middle + 1;
            else high = middle - 1;
        }
        return false;
    }
}
