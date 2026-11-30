using System.Collections.Frozen;
using System.Data;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Search.Scope;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Corfedo.Features.Search.State;

/// <summary>
/// Loads tenant authorization for <see cref="SnapshotStore{TKey, TValue}"/>. A value depends on its tenant's access, member,
/// group, catalogue and saved-context rows and on the security state of each member.
/// <list type="bullet">
/// <item>A change to some subjects (repositories, members, groups, saved contexts, actor security) reads only their rows and
/// rebuilds from the retained rows. Tenant-wide changes, legacy rows without a subject and more than
/// <see cref="MaximumDeltaSubjects"/> subjects load in full; a delta that fails is logged and loads in full.</item>
/// <item>A delta installs only if the tenant's access and catalogue revisions it read equal the highest revisions of the value
/// and the rows applied to it. Revisions advance under row locks and the feed delivers them in commit order, so equality means
/// every transaction the delta can see has delivered its rows; otherwise the refresh waits for the next tick.</item>
/// </list>
/// </summary>
public sealed class TenantAuthorizationSource(ReadContextFactory contexts, ILogger<TenantAuthorizationSource> logger)
    : ISnapshotSource<Guid, TenantAuthorization>
{
    // Beyond this many changed subjects (bulk discovery) a full load reads less than the deltas would.
    internal const int MaximumDeltaSubjects = 1000;

    public static string Name => "TenantAuthorization";
    public static IReadOnlySet<ChangeKind> Kinds { get; } = FrozenSet.Create(ChangeKind.TenantAccess, ChangeKind.MemberAccess,
        ChangeKind.GroupAccess, ChangeKind.Catalogue, ChangeKind.SavedContext, ChangeKind.ActorSecurity);

    public async Task<TenantAuthorization?> LoadAsync(Guid tenant, long maximumBytes, CancellationToken cancellationToken) =>
        new(await ReadAsync(tenant, maximumBytes, cancellationToken));

    public long Size(TenantAuthorization value) => value.Bytes;

    public void Tags(Guid tenant, TenantAuthorization value, ICollection<SnapshotTag> tags)
    {
        foreach (var kind in TenantKinds) tags.Add(new(kind, tenant, null));
        foreach (var actor in value.Members) tags.Add(Actor(actor));
    }

    public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags)
    {
        if (row.Kind == ChangeKind.ActorSecurity && Guid.TryParse(row.Key, out var actor)) tags.Add(Actor(actor));
        else if (row.TenantId is { } tenant && TenantKinds.Contains(row.Kind)) tags.Add(new(row.Kind, tenant, null));
    }

    // A load has no member set until it finishes, so any actor's security change may affect it.
    public bool MayAffectLoading(Guid tenant, ChangeFeedRow row) =>
        TenantKinds.Contains(row.Kind) && row.TenantId == tenant || row.Kind == ChangeKind.ActorSecurity;

    public async Task<SnapshotRefresh<TenantAuthorization>?> RefreshAsync(Guid tenant, TenantAuthorization current, IReadOnlyList<ChangeFeedRow> rows,
        CancellationToken cancellationToken)
    {
        if (Subjects.Of(rows, current) is not { } subjects || subjects.Count > MaximumDeltaSubjects) return null;
        try
        {
            return await DeltaAsync(tenant, current, subjects, cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.DeltaFailed(error);
            return null;
        }
    }

    // Tenant-scoped kinds whose rows change a held value.
    private static readonly ChangeKind[] TenantKinds =
        [ChangeKind.TenantAccess, ChangeKind.MemberAccess, ChangeKind.GroupAccess, ChangeKind.Catalogue, ChangeKind.SavedContext];

    private static SnapshotTag Actor(Guid actor) => new(ChangeKind.ActorSecurity, null, actor.ToString());

    private async Task<SnapshotRefresh<TenantAuthorization>> DeltaAsync(Guid tenant, TenantAuthorization current, Subjects subjects,
        CancellationToken ct)
    {
        await using var db = contexts.ForTenant(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var access = await AccessRevision(db, tenant, ct);
        var catalogue = await CatalogueRevision(db, tenant, ct);
        if (access != subjects.AccessRevision || catalogue != subjects.CatalogueRevision)
        {
            await transaction.CommitAsync(ct);
            return SnapshotRefresh<TenantAuthorization>.Wait;
        }
        Guid[] actors = [.. subjects.Actors], groups = [.. subjects.Groups], contextIds = [.. subjects.Contexts];
        var groupMembers = await ListAsync(groups, GroupMembersOfGroups);
        // A group's tenant roles reach its members' access rows, before and after the change.
        var accessActors = subjects.Actors.Concat(subjects.SecurityActors)
            .Concat(current.Rows.GroupMembers.Where(x => subjects.Groups.Contains(x.GroupId)).Select(x => x.ActorId))
            .Concat(groupMembers.Select(x => x.ActorId)).ToHashSet();
        var read = new TenantAuthorizationRows
        {
            TenantId = tenant, AccessRevision = access, CatalogueRevision = catalogue,
            Repositories = await ListAsync([.. subjects.Repositories], RepositoriesOf),
            Actors = await ListAsync([.. accessActors], ProductAccessQueries.MembersOf),
            Members = await ListAsync(actors, MembershipsOf),
            ActorGrants = await ListAsync(actors, ActorGrantsOf),
            GroupGrants = await ListAsync(groups, GroupGrantsOf),
            GroupMembers = [.. groupMembers.Concat(await ListAsync(actors, GroupMembersOfActors)).Distinct()],
            Contexts = [.. (await ListAsync(actors, ContextsOfActors)).Concat(await ListAsync(contextIds, ContextsOf)).Distinct()]
        };
        await transaction.CommitAsync(ct);
        return new(new(Merge(current.Rows, read, subjects, accessActors)), false);

        // Subjects without changes issue no command.
        async Task<List<T>> ListAsync<TId, T>(TId[] ids, Func<CorfedoDbContext, Guid, TId[], IAsyncEnumerable<T>> query)
        {
            var list = new List<T>();
            if (ids.Length == 0) return list;
            await foreach (var row in query(db, tenant, ids).WithCancellation(ct)) list.Add(row);
            return list;
        }
    }

    // The retained rows with every changed subject's rows replaced by the rows read for it.
    private static TenantAuthorizationRows Merge(TenantAuthorizationRows retained, TenantAuthorizationRows read, Subjects subjects,
        HashSet<Guid> accessActors) => new()
    {
        TenantId = retained.TenantId, AccessRevision = read.AccessRevision, CatalogueRevision = read.CatalogueRevision,
        Repositories = subjects.Repositories.Count == 0 ? retained.Repositories : MergeById(retained.Repositories, subjects.Repositories, read.Repositories),
        Actors = accessActors.Count == 0 ? retained.Actors : [.. retained.Actors.Where(x => !accessActors.Contains(x.ActorId)), .. read.Actors],
        Members = subjects.Actors.Count == 0 ? retained.Members : [.. retained.Members.Where(x => !subjects.Actors.Contains(x)), .. read.Members],
        ActorGrants = subjects.Actors.Count == 0 ? retained.ActorGrants
            : [.. retained.ActorGrants.Where(x => !subjects.Actors.Contains(x.Principal)), .. read.ActorGrants],
        GroupGrants = subjects.Groups.Count == 0 ? retained.GroupGrants
            : [.. retained.GroupGrants.Where(x => !subjects.Groups.Contains(x.Principal)), .. read.GroupGrants],
        GroupMembers = subjects.Actors.Count == 0 && subjects.Groups.Count == 0 ? retained.GroupMembers
            : [.. retained.GroupMembers.Where(x => !subjects.Actors.Contains(x.ActorId) && !subjects.Groups.Contains(x.GroupId)), .. read.GroupMembers],
        Contexts = subjects.Actors.Count == 0 && subjects.Contexts.Count == 0 ? retained.Contexts
            : [.. retained.Contexts.Where(x => !(x.ActorId is { } actor && subjects.Actors.Contains(actor)) && !subjects.Contexts.Contains(x.ContextId)),
                .. read.Contexts]
    };

    // Both lists are ordered by repository ID; the result keeps that order.
    private static AuthorizedRepositoryName[] MergeById(IReadOnlyList<AuthorizedRepositoryName> retained, HashSet<long> changed,
        IReadOnlyList<AuthorizedRepositoryName> read)
    {
        var merged = new List<AuthorizedRepositoryName>(retained.Count + read.Count);
        var next = 0;
        foreach (var repository in retained)
        {
            while (next < read.Count && read[next].RepositoryId < repository.RepositoryId) merged.Add(read[next++]);
            if (!changed.Contains(repository.RepositoryId)) merged.Add(repository);
        }
        while (next < read.Count) merged.Add(read[next++]);
        return [.. merged];
    }

    private async Task<TenantAuthorizationRows> ReadAsync(Guid tenant, long maximumBytes, CancellationToken ct)
    {
        // A system read scoped to the tenant; every query also filters the tenant explicitly.
        await using var db = contexts.ForTenant(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        long bytes = 1024;
        var access = await AccessRevision(db, tenant, ct);
        var catalogue = await CatalogueRevision(db, tenant, ct);
        var repositories = await ReadAsync(ProductAccessQueries.ActiveRepositories(db, tenant).OrderBy(x => x.RepositoryId)
            .Select(x => new AuthorizedRepositoryName { RepositoryId = x.RepositoryId, Provider = x.Provider.ToString(), ForgeOrigin = x.ForgeOrigin,
                Name = x.CurrentName, IndexingEnabled = x.IndexingEnabled, Archived = x.Archived, Fork = x.Fork, Visibility = x.Visibility, Gone = x.GoneSince != null })
            .TagWith("Tenant authorization repositories"), TenantAuthorization.RepositoryBytes);
        var actors = await ReadAsync(ProductAccessQueries.Members(db, tenant).TagWith("Tenant authorization actors"), x => 256L + x.TenantName.Length * 2L);
        var members = await ReadAsync(db.Memberships.AsNoTracking().Where(x => x.TenantId == tenant).Select(x => x.ActorId)
            .TagWith("Tenant authorization members"), _ => 24);
        var actorGrants = await ReadAsync(db.RepositoryActorGrants.AsNoTracking().Where(x => x.TenantId == tenant)
            .Select(x => new RepositoryGrantRow { Principal = x.ActorId, RepositoryId = x.RepositoryId, Role = x.Role })
            .TagWith("Tenant authorization actor grants"), _ => 64);
        var groupGrants = await ReadAsync(db.RepositoryGroupGrants.AsNoTracking().Where(x => x.TenantId == tenant)
            .Select(x => new RepositoryGrantRow { Principal = x.GroupId, RepositoryId = x.RepositoryId, Role = x.Role })
            .TagWith("Tenant authorization group grants"), _ => 64);
        var groupMembers = await ReadAsync(db.GroupMembers.AsNoTracking().Where(x => x.TenantId == tenant)
            .Select(x => new GroupMemberRow { GroupId = x.GroupId, ActorId = x.ActorId })
            .TagWith("Tenant authorization group members"), _ => 64);
        // One ordered join includes empty contexts.
        var savedContexts = await ReadAsync((from context in db.SavedRepositoryContexts.AsNoTracking()
            where context.TenantId == tenant
            join member in db.SavedContextRepositories.AsNoTracking().Where(x => x.TenantId == tenant)
                on context.ContextId equals member.ContextId into membership
            from member in membership.DefaultIfEmpty()
            orderby context.ContextId, (long?)member.RepositoryId
            select new SavedContextRow { ContextId = context.ContextId, ActorId = context.ActorId, Name = context.Name,
                Revision = context.Revision, RepositoryId = (long?)member.RepositoryId })
            .TagWith("Tenant authorization saved contexts"), x => 96L + x.Name.Length * 2L);
        await transaction.CommitAsync(ct);
        return new() { TenantId = tenant, AccessRevision = access, CatalogueRevision = catalogue, Repositories = repositories, Actors = actors,
            Members = members, ActorGrants = actorGrants, GroupGrants = groupGrants, GroupMembers = groupMembers, Contexts = savedContexts };

        async Task<IReadOnlyList<T>> ReadAsync<T>(IQueryable<T> query, Func<T, long> size)
        {
            var rows = new List<T>();
            await foreach (var row in query.AsAsyncEnumerable().WithCancellation(ct))
            {
                bytes += size(row);
                if (bytes > maximumBytes)
                    throw new OperationFailure(FailureCode.ResourceExhausted, "The tenant authorization exceeds the configured store capacity.");
                rows.Add(row);
            }
            return rows.AsReadOnly();
        }
    }

    // Compiled reads of the full load's rows for changed subjects, tagged as the full load's queries for the same rows;
    // TenantAuthorizationDeltaTests compares them with the full load.
    private static readonly Func<CorfedoDbContext, Guid, CancellationToken, Task<long>> AccessRevisionQuery = EF.CompileAsyncQuery(
        (CorfedoDbContext db, Guid tenant, CancellationToken ct) => db.TenantAccessStates.AsNoTracking().Where(x => x.TenantId == tenant)
            .Select(x => x.Revision).TagWith("Tenant authorization access revision").SingleOrDefault());

    private static readonly Func<CorfedoDbContext, Guid, CancellationToken, Task<long>> CatalogueRevisionQuery = EF.CompileAsyncQuery(
        (CorfedoDbContext db, Guid tenant, CancellationToken ct) => db.TenantCatalogueStates.AsNoTracking().Where(x => x.TenantId == tenant)
            .Select(x => x.Revision).TagWith("Tenant authorization catalogue revision").SingleOrDefault());

    internal static readonly Func<CorfedoDbContext, Guid, long[], IAsyncEnumerable<AuthorizedRepositoryName>> RepositoriesOf = EF.CompileAsyncQuery(
        (CorfedoDbContext db, Guid tenant, long[] ids) => db.Repositories.AsNoTracking()
            .Where(x => x.TenantId == tenant && x.Lifecycle == RepositoryLifecycle.Active && ids.Contains(x.RepositoryId))
            .OrderBy(x => x.RepositoryId)
            .Select(x => new AuthorizedRepositoryName { RepositoryId = x.RepositoryId, Provider = x.Provider.ToString(), ForgeOrigin = x.ForgeOrigin,
                Name = x.CurrentName, IndexingEnabled = x.IndexingEnabled, Archived = x.Archived, Fork = x.Fork, Visibility = x.Visibility, Gone = x.GoneSince != null })
            .TagWith("Tenant authorization repositories"));

    internal static readonly Func<CorfedoDbContext, Guid, Guid[], IAsyncEnumerable<Guid>> MembershipsOf = EF.CompileAsyncQuery(
        (CorfedoDbContext db, Guid tenant, Guid[] actors) => db.Memberships.AsNoTracking()
            .Where(x => x.TenantId == tenant && actors.Contains(x.ActorId)).Select(x => x.ActorId).TagWith("Tenant authorization members"));

    internal static readonly Func<CorfedoDbContext, Guid, Guid[], IAsyncEnumerable<RepositoryGrantRow>> ActorGrantsOf = EF.CompileAsyncQuery(
        (CorfedoDbContext db, Guid tenant, Guid[] actors) => db.RepositoryActorGrants.AsNoTracking()
            .Where(x => x.TenantId == tenant && actors.Contains(x.ActorId))
            .Select(x => new RepositoryGrantRow { Principal = x.ActorId, RepositoryId = x.RepositoryId, Role = x.Role }).TagWith("Tenant authorization actor grants"));

    internal static readonly Func<CorfedoDbContext, Guid, Guid[], IAsyncEnumerable<RepositoryGrantRow>> GroupGrantsOf = EF.CompileAsyncQuery(
        (CorfedoDbContext db, Guid tenant, Guid[] groups) => db.RepositoryGroupGrants.AsNoTracking()
            .Where(x => x.TenantId == tenant && groups.Contains(x.GroupId))
            .Select(x => new RepositoryGrantRow { Principal = x.GroupId, RepositoryId = x.RepositoryId, Role = x.Role }).TagWith("Tenant authorization group grants"));

    internal static readonly Func<CorfedoDbContext, Guid, Guid[], IAsyncEnumerable<GroupMemberRow>> GroupMembersOfActors = EF.CompileAsyncQuery(
        (CorfedoDbContext db, Guid tenant, Guid[] actors) => db.GroupMembers.AsNoTracking()
            .Where(x => x.TenantId == tenant && actors.Contains(x.ActorId)).Select(x => new GroupMemberRow { GroupId = x.GroupId, ActorId = x.ActorId })
            .TagWith("Tenant authorization group members"));

    internal static readonly Func<CorfedoDbContext, Guid, Guid[], IAsyncEnumerable<GroupMemberRow>> GroupMembersOfGroups = EF.CompileAsyncQuery(
        (CorfedoDbContext db, Guid tenant, Guid[] groups) => db.GroupMembers.AsNoTracking()
            .Where(x => x.TenantId == tenant && groups.Contains(x.GroupId)).Select(x => new GroupMemberRow { GroupId = x.GroupId, ActorId = x.ActorId })
            .TagWith("Tenant authorization group members"));

    internal static readonly Func<CorfedoDbContext, Guid, Guid[], IAsyncEnumerable<SavedContextRow>> ContextsOfActors = EF.CompileAsyncQuery(
        (CorfedoDbContext db, Guid tenant, Guid[] actors) =>
            (from context in db.SavedRepositoryContexts.AsNoTracking()
            where context.TenantId == tenant && context.ActorId != null && actors.Contains(context.ActorId.Value)
            join member in db.SavedContextRepositories.AsNoTracking().Where(x => x.TenantId == tenant)
                on context.ContextId equals member.ContextId into membership
            from member in membership.DefaultIfEmpty()
            select new SavedContextRow { ContextId = context.ContextId, ActorId = context.ActorId, Name = context.Name,
                Revision = context.Revision, RepositoryId = (long?)member.RepositoryId }).TagWith("Tenant authorization saved contexts"));

    internal static readonly Func<CorfedoDbContext, Guid, Guid[], IAsyncEnumerable<SavedContextRow>> ContextsOf = EF.CompileAsyncQuery(
        (CorfedoDbContext db, Guid tenant, Guid[] ids) =>
            (from context in db.SavedRepositoryContexts.AsNoTracking()
            where context.TenantId == tenant && ids.Contains(context.ContextId)
            join member in db.SavedContextRepositories.AsNoTracking().Where(x => x.TenantId == tenant)
                on context.ContextId equals member.ContextId into membership
            from member in membership.DefaultIfEmpty()
            select new SavedContextRow { ContextId = context.ContextId, ActorId = context.ActorId, Name = context.Name,
                Revision = context.Revision, RepositoryId = (long?)member.RepositoryId }).TagWith("Tenant authorization saved contexts"));

    private static Task<long> AccessRevision(CorfedoDbContext db, Guid tenant, CancellationToken ct) => AccessRevisionQuery(db, tenant, ct);
    private static Task<long> CatalogueRevision(CorfedoDbContext db, Guid tenant, CancellationToken ct) => CatalogueRevisionQuery(db, tenant, ct);

    // The subjects a set of applied rows changed and the highest revisions they carry, or null when they require a full load.
    private sealed class Subjects
    {
        public HashSet<long> Repositories { get; } = [];
        // Members whose membership, grants, group memberships and saved contexts are read again.
        public HashSet<Guid> Actors { get; } = [];
        // Actors whose access row alone is read again.
        public HashSet<Guid> SecurityActors { get; } = [];
        public HashSet<Guid> Groups { get; } = [];
        public HashSet<Guid> Contexts { get; } = [];
        public long AccessRevision { get; private set; }
        public long CatalogueRevision { get; private set; }
        public int Count => Repositories.Count + Actors.Count + SecurityActors.Count + Groups.Count + Contexts.Count;

        public static Subjects? Of(IReadOnlyList<ChangeFeedRow> rows, TenantAuthorization current)
        {
            var subjects = new Subjects { AccessRevision = current.AccessRevision, CatalogueRevision = current.CatalogueRevision };
            foreach (var row in rows)
            {
                switch (row.Kind)
                {
                    case ChangeKind.MemberAccess when Guid.TryParse(row.Key, out var actor): subjects.Actors.Add(actor); break;
                    case ChangeKind.GroupAccess when Guid.TryParse(row.Key, out var group): subjects.Groups.Add(group); break;
                    case ChangeKind.ActorSecurity when Guid.TryParse(row.Key, out var actor): subjects.SecurityActors.Add(actor); break;
                    case ChangeKind.Catalogue when long.TryParse(row.Key, out var repository): subjects.Repositories.Add(repository); break;
                    case ChangeKind.SavedContext when Guid.TryParse(row.Key, out var context): subjects.Contexts.Add(context); break;
                    default: return null;
                }
                if (row.Kind is ChangeKind.MemberAccess or ChangeKind.GroupAccess)
                    subjects.AccessRevision = Math.Max(subjects.AccessRevision, row.Revision);
                else if (row.Kind is ChangeKind.Catalogue or ChangeKind.SavedContext)
                    subjects.CatalogueRevision = Math.Max(subjects.CatalogueRevision, row.Revision);
            }
            return subjects;
        }
    }
}

internal static partial class TenantAuthorizationSourceLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant authorization delta failed; loading the tenant in full.")]
    internal static partial void DeltaFailed(this ILogger logger, Exception error);
}
