using System.Collections.Frozen;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Runtime.Authorization;
using Corfedo.Features.Search.Scope;

namespace Corfedo.Features.Search.State;

/// <summary>
/// Immutable authorization state of one tenant. The repository table is held once; each admitted actor keeps its base
/// repository permissions, group IDs, direct grants and usable saved contexts (its personal contexts, then the workspace contexts), and
/// each group its grants. A request evaluates its actor's repositories from these; no per-actor repository set is stored.
/// </summary>
public sealed class TenantAuthorization
{
    private static readonly IReadOnlyList<long> NoIds = Array.AsReadOnly(Array.Empty<long>());
    private static readonly IReadOnlyList<AuthorizedRepositoryName> NoNames = Array.AsReadOnly(Array.Empty<AuthorizedRepositoryName>());
    private readonly long[] _ids;
    private readonly FrozenDictionary<Guid, Principal> _actors;
    private readonly FrozenDictionary<Guid, RepositoryGrant[]> _groups;
    private readonly FrozenSet<Guid> _members;

    public Guid TenantId { get; }
    // Active repositories in ID order.
    public IReadOnlyList<AuthorizedRepositoryName> Repositories { get; }
    public IReadOnlyList<long> RepositoryIds { get; }
    // Estimated retained size of the built tables and the rows they were built from, charged against the store's memory limit.
    public long Bytes { get; }
    // The part of Bytes that the retained rows add.
    public long RowBytes { get; }
    // The tenant access and catalogue revisions this value reflects.
    public long AccessRevision => Rows.AccessRevision;
    public long CatalogueRevision => Rows.CatalogueRevision;
    // Kept so a change to some subjects rebuilds from these rows with only those subjects read again.
    internal TenantAuthorizationRows Rows { get; }

    internal TenantAuthorization(TenantAuthorizationRows rows)
    {
        Rows = rows;
        TenantId = rows.TenantId;
        var repositories = rows.Repositories.ToArray();
        _ids = repositories.Select(x => x.RepositoryId).ToArray();
        for (var i = 1; i < _ids.Length; i++)
            if (_ids[i] <= _ids[i - 1]) throw new InvalidOperationException("Tenant repositories must be ordered by ID.");
        Repositories = Array.AsReadOnly(repositories);
        RepositoryIds = Array.AsReadOnly(_ids);
        long bytes = 1024 + repositories.Sum(x => RepositoryBytes(x));
        var groups = new Dictionary<Guid, RepositoryGrant[]>();
        foreach (var group in rows.GroupGrants.GroupBy(x => x.Principal))
        {
            groups.Add(group.Key, Grants(group));
            bytes += 64 + groups[group.Key].Length * 16L;
        }
        _groups = groups.ToFrozenDictionary();
        var memberships = rows.GroupMembers.ToLookup(x => x.ActorId, x => x.GroupId);
        var direct = rows.ActorGrants.ToLookup(x => x.Principal);
        var (contexts, workspace) = Contexts(rows.Contexts, ref bytes);
        var actors = new Dictionary<Guid, Principal>();
        foreach (var access in rows.Actors)
        {
            var principal = new Principal
            {
                // Rows of actors read at different times all report the tenant revision of the whole value.
                Access = access.AccessRevision == rows.AccessRevision ? access : access with { AccessRevision = rows.AccessRevision },
                Groups = memberships[access.ActorId].Where(groups.ContainsKey).Distinct().ToArray(),
                Grants = Grants(direct[access.ActorId]),
                Contexts = contexts.TryGetValue(access.ActorId, out var personal) ? Array.AsReadOnly([.. personal, .. workspace]) : workspace
            };
            actors.Add(access.ActorId, principal);
            bytes += 256 + access.TenantName.Length * 2L + principal.Groups.Length * 16L + principal.Grants.Length * 16L
                + (principal.Contexts == workspace ? 0 : principal.Contexts.Count * 8L);
        }
        _actors = actors.ToFrozenDictionary();
        _members = rows.Members.ToFrozenSet();
        bytes += _members.Count * 24L;
        // Repository names and actor access rows are shared with the tables above.
        RowBytes = 8L * repositories.Length + 24L * rows.Members.Count
            + 64L * (rows.ActorGrants.Count + rows.GroupGrants.Count + rows.GroupMembers.Count) + rows.Contexts.Sum(x => 96L + x.Name.Length * 2L);
        Bytes = bytes + RowBytes;

        RepositoryGrant[] Grants(IEnumerable<RepositoryGrantRow> grants)
        {
            var merged = new SortedDictionary<int, RepositoryPermissions>();
            foreach (var grant in grants)
            {
                // Grants on repositories outside the active table grant nothing.
                var index = Array.BinarySearch(_ids, grant.RepositoryId);
                if (index >= 0) merged[index] = merged.GetValueOrDefault(index) | RoleExpansion.Of(grant.Role);
            }
            return merged.Select(x => new RepositoryGrant { Index = x.Key, Permissions = x.Value }).ToArray();
        }
    }

    // Actors whose security state can change this tenant's authorization.
    internal IReadOnlyCollection<Guid> Members => _members;

    /// <summary>
    /// The caller's product access and the repositories whose permissions, limited by the delegated ceiling and the
    /// connection's selection, include every required permission. Inactive tenants, actors or memberships are denied.
    /// </summary>
    public (ProductAccess Product, RepositoryEntitlements Permissions) Evaluate(InvocationAuthority caller, RepositoryPermissions required)
    {
        var actor = Admitted(caller);
        var selection = caller.Selection.Repositories;
        IReadOnlyList<long> ids;
        IReadOnlyList<AuthorizedRepositoryName> names;
        if ((caller.Permissions.Repository & required) != required) (ids, names) = (NoIds, NoNames);
        else if ((actor.Access.RepositoryPermissions & required) == required)
            (ids, names) = selection.Mode == ResourceSelectionMode.All ? (RepositoryIds, Repositories)
                : Select(selection.Ids.Select(id => Array.BinarySearch(_ids, id)).Where(index => index >= 0));
        else (ids, names) = Select(Granted(actor, required).Where(index => selection.Contains(_ids[index])));
        return (actor.Access, new() { RepositoryIds = ids, Names = names, Whole = ids.Count == _ids.Length, Contexts = actor.Contexts });
    }

    /// <summary>
    /// The caller's repositories with IDs above <paramref name="afterRepositoryId"/>, in ID order, as <see cref="Evaluate"/> selects
    /// them, each with its base and granted permissions limited by the delegated ceiling.
    /// </summary>
    public (ProductAccess Product, IEnumerable<PermittedRepository> Repositories) List(InvocationAuthority caller, RepositoryPermissions required,
        long? afterRepositoryId)
    {
        var actor = Admitted(caller);
        var ceiling = caller.Permissions.Repository;
        if ((ceiling & required) != required) return (actor.Access, []);
        var selection = caller.Selection.Repositories;
        var start = afterRepositoryId is { } after ? Array.BinarySearch(_ids, after) is var found && found >= 0 ? found + 1 : ~found : 0;
        var granted = actor.Access.RepositoryPermissions;
        var grants = GrantsOf(actor);
        IEnumerable<RepositoryGrant> candidates = (granted & required) == required
            ? Enumerable.Range(start, _ids.Length - start).Select(index => new RepositoryGrant { Index = index,
                Permissions = grants.GetValueOrDefault(index) })
            : grants.Where(x => x.Key >= start).OrderBy(x => x.Key).Select(x => new RepositoryGrant { Index = x.Key, Permissions = x.Value });
        return (actor.Access, candidates.Where(x => ((granted | x.Permissions) & required) == required && selection.Contains(_ids[x.Index]))
            .Select(x => new PermittedRepository { Repository = Repositories[x.Index], Permissions = (granted | x.Permissions) & ceiling }));
    }

    // The caller's tenant permissions within its delegation.
    public TenantPermissions DelegatedTenantPermissions(InvocationAuthority caller) => Admitted(caller).Access.TenantPermissions & caller.Permissions.Tenant;

    private Principal Admitted(InvocationAuthority caller) =>
        caller.TenantId == TenantId && _actors.TryGetValue(caller.ActorId, out var actor) ? actor
            : throw new OperationFailure(FailureCode.PermissionDenied, "Current product access is required.");

    // The actor's direct and group grants merged per repository index.
    private Dictionary<int, RepositoryPermissions> GrantsOf(Principal actor)
    {
        var merged = new Dictionary<int, RepositoryPermissions>();
        foreach (var grant in actor.Groups.SelectMany(group => _groups[group]).Concat(actor.Grants))
            merged[grant.Index] = merged.GetValueOrDefault(grant.Index) | grant.Permissions;
        return merged;
    }

    private (IReadOnlyList<long>, IReadOnlyList<AuthorizedRepositoryName>) Select(IEnumerable<int> indices)
    {
        var selected = indices.ToArray();
        if (selected.Length == 0) return (NoIds, NoNames);
        return (Array.AsReadOnly(selected.Select(index => _ids[index]).ToArray()),
            Array.AsReadOnly(selected.Select(index => Repositories[index]).ToArray()));
    }

    // Indices, in order, of repositories whose base permissions together with the actor's and its groups' grants cover required.
    private IEnumerable<int> Granted(Principal actor, RepositoryPermissions required)
    {
        var granted = actor.Access.RepositoryPermissions;
        if (actor.Groups.Length == 0)
            return actor.Grants.Where(x => ((granted | x.Permissions) & required) == required).Select(x => x.Index);
        return GrantsOf(actor).Where(x => ((granted | x.Value) & required) == required).Select(x => x.Key).Order();
    }

    // Personal contexts by owner and the workspace contexts, each in ID order.
    private static (Dictionary<Guid, OwnedRepositoryContext[]> Personal, IReadOnlyList<OwnedRepositoryContext> Workspace) Contexts(
        IEnumerable<SavedContextRow> rows, ref long bytes)
    {
        var personal = new Dictionary<Guid, List<OwnedRepositoryContext>>();
        var workspace = new List<OwnedRepositoryContext>();
        foreach (var context in rows.GroupBy(x => x.ContextId))
        {
            var first = context.First();
            var members = context.Where(x => x.RepositoryId is not null).Select(x => x.RepositoryId!.Value).Order().ToArray();
            var list = workspace;
            if (first.ActorId is { } actor && !personal.TryGetValue(actor, out list)) personal.Add(actor, list = []);
            list.Add(new() { ContextId = first.ContextId, Name = first.Name, Revision = first.Revision, RepositoryIds = Array.AsReadOnly(members),
                Owner = first.ActorId is null ? SavedContextOwner.Workspace : SavedContextOwner.Personal });
            bytes += 512L + first.Name.Length * 2L + members.Length * 8L;
        }
        return (personal.ToDictionary(x => x.Key, x => x.Value.OrderBy(c => c.ContextId).ToArray()),
            Array.AsReadOnly(workspace.OrderBy(c => c.ContextId).ToArray()));
    }

    internal static long RepositoryBytes(AuthorizedRepositoryName repository) =>
        160L + 2L * (repository.Provider.Length + repository.ForgeOrigin.Length + repository.Name.Length);

    private sealed class Principal
    {
        public required ProductAccess Access { get; init; }
        public required Guid[] Groups { get; init; }
        public required RepositoryGrant[] Grants { get; init; }
        public required IReadOnlyList<OwnedRepositoryContext> Contexts { get; init; }
    }

    private readonly record struct RepositoryGrant
    {
        public int Index { get; init; }
        public RepositoryPermissions Permissions { get; init; }
    }
}

public sealed record PermittedRepository
{
    public required AuthorizedRepositoryName Repository { get; init; }
    public required RepositoryPermissions Permissions { get; init; }
}

/// <summary>
/// The rows one tenant authorization is built from: read in one consistent transaction, or retained rows with some subjects
/// replaced by rows read at the revisions given here.
/// </summary>
internal sealed record TenantAuthorizationRows
{
    public required Guid TenantId { get; init; }
    public required long AccessRevision { get; init; }
    public required long CatalogueRevision { get; init; }
    public required IReadOnlyList<AuthorizedRepositoryName> Repositories { get; init; }
    // Admitted actors with their base repository and tenant permissions.
    public required IReadOnlyList<ProductAccess> Actors { get; init; }
    // Every actor with a membership row in any state.
    public required IReadOnlyList<Guid> Members { get; init; }
    public required IReadOnlyList<RepositoryGrantRow> ActorGrants { get; init; }
    public required IReadOnlyList<RepositoryGrantRow> GroupGrants { get; init; }
    public required IReadOnlyList<GroupMemberRow> GroupMembers { get; init; }
    public required IReadOnlyList<SavedContextRow> Contexts { get; init; }
}

// A repository grant to an actor or a group.
internal sealed record RepositoryGrantRow
{
    public required Guid Principal { get; init; }
    public required long RepositoryId { get; init; }
    public required RepositoryRole Role { get; init; }
}

internal sealed record GroupMemberRow
{
    public required Guid GroupId { get; init; }
    public required Guid ActorId { get; init; }
}

// One saved context member, or the context alone when it has no repositories.
internal sealed record SavedContextRow
{
    public required Guid ContextId { get; init; }
    // Null for a workspace context.
    public required Guid? ActorId { get; init; }
    public required string Name { get; init; }
    public required long Revision { get; init; }
    public long? RepositoryId { get; init; }
}
