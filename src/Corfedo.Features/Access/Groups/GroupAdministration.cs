using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using ChangeKind = Corfedo.Data.Entities.System.ChangeKind;
using RepositoryRole = Corfedo.Data.Entities.Catalog.RepositoryRole;

namespace Corfedo.Features.Access.Groups;

/// <summary>
/// Group writes hold the tenant access lock, check the group's revision and announce the group, plus every member whose effective
/// permissions change so their client connections re-evaluate. Escalation checks follow the permission model: a caller grants or removes
/// only permissions it holds itself, including through the invocation's delegation.
/// </summary>
internal static class GroupAdministration
{
    public static async Task<(TenantAccessState Access, Group Group)> LockAsync(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller,
        Guid groupId, long expectedRevision, CancellationToken cancellationToken)
    {
        var access = await LockAsync(db, authorization, caller, cancellationToken);
        var group = await db.Groups.SingleOrDefaultAsync(x => x.GroupId == groupId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The group does not exist.");
        if (group.Revision != expectedRevision) throw new OperationFailure(FailureCode.RevisionChanged, "This group changed. Reload.");
        return (access, group);
    }

    public static async Task<TenantAccessState> LockAsync(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller,
        CancellationToken cancellationToken)
    {
        var access = await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        return access ?? throw new OperationFailure(FailureCode.RevisionChanged, "Tenant access changed. Reload and retry.");
    }

    /// <summary>Live group names are unique case-insensitively, by the name key the unique index holds.</summary>
    public static async Task RequireUniqueNameAsync(CorfedoDbContext db, Guid tenantId, string name, Guid? excluded, CancellationToken cancellationToken)
    {
        var key = Group.KeyOf(name);
        if (await db.Groups.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && !x.IsDeleted && x.NameKey == key && (excluded == null || x.GroupId != excluded),
                cancellationToken))
            throw new OperationFailure(FailureCode.AlreadyExists, "A group with this name already exists.");
    }

    /// <summary>
    /// The connection of a claims source: a workspace connection, not removed, whose working or candidate revision names a groups claim, with
    /// the claim values in ordinal order.
    /// </summary>
    public static async Task<string[]> ClaimsSourceAsync(CorfedoDbContext db, GroupClaimsSource claims, CancellationToken cancellationToken)
    {
        var connection = await db.SignInConnections.AsNoTracking()
                .SingleOrDefaultAsync(x => x.ConnectionId == claims.ConnectionId && x.State != SignInConnectionState.Removed, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The sign-in connection does not exist.");
        if (!await db.SignInConnectionRevisions.AnyAsync(x => x.ConnectionId == connection.ConnectionId && x.GroupsClaim != null
                && (x.Revision == connection.WorkingRevision || x.Revision == connection.CandidateRevision), cancellationToken))
            throw new OperationFailure(FailureCode.FailedPrecondition, $"{connection.Name} does not read a groups claim. Set its groups claim first.");
        return [.. claims.Values.Order(StringComparer.Ordinal)];
    }

    public static void AddClaimValues(CorfedoDbContext db, Group group, IEnumerable<string> values) =>
        db.GroupClaimValues.AddRange(values.Select(value => new GroupClaimValue { TenantId = group.TenantId, GroupId = group.GroupId, ClaimValue = value }));

    public static DelegatedPermissions Conferred(IEnumerable<TenantRole> roles) => roles.Aggregate(DelegatedPermissions.None, (all, role) =>
    {
        var conferred = RoleExpansion.Of(role);
        return new() { Tenant = all.Tenant | conferred.Tenant, Repository = all.Repository | conferred.Repository };
    });

    /// <summary>Requires every permission the group's bindings confer: its tenant roles, and its roles on each bound repository.</summary>
    public static async Task RequireConferredAsync(CorfedoDbContext db, IApplicationAccess authorization, Guid groupId, CancellationToken cancellationToken)
    {
        var bindings = await BindingsAsync(db, groupId, cancellationToken);
        if (bindings.TenantRoles.Count > 0)
            await authorization.RequireTenantRolePermissionsAsync(Conferred(bindings.TenantRoles), cancellationToken);
        if (await UnheldAsync(authorization, bindings, RepositoryPermissions.None, cancellationToken) > 0)
            throw new OperationFailure(FailureCode.PermissionDenied, "Adding members requires every permission the group's bindings confer.");
    }

    /// <summary>The number of the group's bindings the caller could not remove directly.</summary>
    public static async Task<int> UnremovableAsync(CorfedoDbContext db, IApplicationAccess authorization, GroupBindings bindings,
        CancellationToken cancellationToken)
    {
        var count = 0;
        foreach (var role in bindings.TenantRoles)
        {
            try
            {
                await authorization.RequireTenantRolePermissionsAsync(RoleExpansion.Of(role), cancellationToken);
            }
            catch (OperationFailure failure) when (failure.Code == FailureCode.PermissionDenied)
            {
                count++;
            }
        }
        return count + await UnheldAsync(authorization, bindings, RepositoryPermissions.AdministrationWrite, cancellationToken);
    }

    public static async Task<GroupBindings> BindingsAsync(CorfedoDbContext db, Guid groupId, CancellationToken cancellationToken) => new()
    {
        TenantRoles = await db.GroupGrants.AsNoTracking().Where(x => x.GroupId == groupId).Select(x => x.Role).OrderBy(x => x).ToListAsync(cancellationToken),
        Repositories = await db.RepositoryGroupGrants.AsNoTracking().Where(x => x.GroupId == groupId)
            .Select(x => new ValueTuple<long, RepositoryRole>(x.RepositoryId, x.Role)).ToListAsync(cancellationToken)
    };

    /// <summary>Announces each actor whose effective permissions changed with the group, at the revision the change committed.</summary>
    public static void AnnounceMembers(CorfedoDbContext db, TenantAccessState access, IEnumerable<Guid> actors)
    {
        foreach (var actor in actors) ChangeFeed.Record(db, ChangeKind.MemberAccess, access.TenantId, actor, access.Revision);
    }

    // Resource bindings whose conferred permissions, plus the extra management permission, the caller lacks on their resource.
    private static async Task<int> UnheldAsync(IApplicationAccess authorization, GroupBindings bindings, RepositoryPermissions repositoryManagement,
        CancellationToken cancellationToken)
    {
        var count = 0;
        foreach (var role in bindings.Repositories.GroupBy(x => x.Role))
        {
            var ids = role.Select(x => x.Id).ToArray();
            count += ids.Length - await authorization.Repositories(repositoryManagement | RoleExpansion.Of(role.Key))
                .CountAsync(x => ids.Contains(x.RepositoryId), cancellationToken);
        }
        return count;
    }
}

internal sealed record GroupBindings
{
    public required IReadOnlyList<TenantRole> TenantRoles { get; init; }
    public required IReadOnlyList<(long Id, RepositoryRole Role)> Repositories { get; init; }
}
