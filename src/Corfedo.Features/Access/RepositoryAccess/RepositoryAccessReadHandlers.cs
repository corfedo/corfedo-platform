using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.Members;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.RepositoryAccess;

/// <summary>
/// Repository access reads: the bindings and tenant-wide sources of one repository, and the sources through which one member has
/// access to it. Subjects are listed by lowercased name, then ID, unnamed last.
/// </summary>
public sealed class RepositoryAccessReadHandlers(CorfedoDbContext db, ICurrentActor caller)
    : IOperationHandler<GetRepositoryAccessRequest, GetRepositoryAccessResponse>,
        IOperationHandler<ExplainRepositoryAccessRequest, ExplainRepositoryAccessResponse>
{
    private const int Limit = 500;

    // Tenant roles that confer repository permissions on every repository.
    private static readonly TenantRole[] RepositoryTenantRoles = [TenantRole.RepositoryAdministrator, TenantRole.RepositoryReader, TenantRole.SecurityManager];

    public async ValueTask<GetRepositoryAccessResponse> Handle(GetRepositoryAccessRequest request, CancellationToken cancellationToken)
    {
        var tenant = caller.TenantId;
        var revision = await db.TenantAccessStates.AsNoTracking().Select(x => x.Revision).SingleAsync(cancellationToken);
        var baseRole = await db.Tenants.AsNoTracking().Select(x => x.BaseRepositoryRole).SingleAsync(cancellationToken);
        var actorBindings = from grant in db.RepositoryActorGrants.AsNoTracking()
            where grant.TenantId == tenant && grant.RepositoryId == request.RepositoryId
            join member in db.Memberships.AsNoTracking() on grant.ActorId equals member.ActorId
            join actor in Actors() on grant.ActorId equals actor.ActorId
            select new Row { Kind = actor.Kind == ActorKind.ServiceAccount ? RepositoryBindingSubjectKind.ServiceAccount : RepositoryBindingSubjectKind.User,
                Id = grant.ActorId, Name = member.DisplayName, Role = (int)grant.Role };
        var groupBindings = from grant in db.RepositoryGroupGrants.AsNoTracking()
            where grant.TenantId == tenant && grant.RepositoryId == request.RepositoryId
            join @group in db.Groups.AsNoTracking() on grant.GroupId equals @group.GroupId
            select new Row { Kind = RepositoryBindingSubjectKind.Group, Id = grant.GroupId, Name = @group.Name, Role = (int)grant.Role };
        var actorRoles = from grant in db.ActorGrants.AsNoTracking()
            where RepositoryTenantRoles.Contains(grant.Role)
            join member in db.Memberships.AsNoTracking() on grant.ActorId equals member.ActorId
            join actor in Actors() on grant.ActorId equals actor.ActorId
            select new Row { Kind = actor.Kind == ActorKind.ServiceAccount ? RepositoryBindingSubjectKind.ServiceAccount : RepositoryBindingSubjectKind.User,
                Id = grant.ActorId, Name = member.DisplayName, Role = (int)grant.Role };
        var groupRoles = from grant in db.GroupGrants.AsNoTracking()
            where RepositoryTenantRoles.Contains(grant.Role)
            join @group in db.Groups.AsNoTracking() on grant.GroupId equals @group.GroupId
            select new Row { Kind = RepositoryBindingSubjectKind.Group, Id = grant.GroupId, Name = @group.Name, Role = (int)grant.Role };
        var bindings = actorBindings.Concat(groupBindings);
        var tenantRoles = actorRoles.Concat(groupRoles);
        return new()
        {
            RepositoryId = request.RepositoryId, AccessRevision = revision,
            Bindings = (await Ordered(bindings).Take(Limit).ToListAsync(cancellationToken))
                .Select(x => new RepositoryBinding { Subject = x.Subject(), Role = (AccessRepositoryRole)x.Role }).ToArray(),
            BindingCount = await bindings.CountAsync(cancellationToken),
            TenantRoleBindings = (await Ordered(tenantRoles).Take(Limit).ToListAsync(cancellationToken))
                .Select(x => new RepositoryTenantRoleBinding { Subject = x.Subject(), Role = (AccessTenantRole)x.Role }).ToArray(),
            TenantRoleBindingCount = await tenantRoles.CountAsync(cancellationToken),
            AdministratorCount = await (from member in db.Memberships.AsNoTracking()
                join actor in Actors() on member.ActorId equals actor.ActorId
                where member.Role == MembershipRole.Administrator && member.State == MembershipState.Active
                    && actor.Kind == ActorKind.User && actor.State == ActorState.Active
                select member).CountAsync(cancellationToken),
            BaseRole = (AccessBaseRepositoryRole)baseRole
        };
    }

    public async ValueTask<ExplainRepositoryAccessResponse> Handle(ExplainRepositoryAccessRequest request, CancellationToken cancellationToken)
    {
        var tenant = caller.TenantId;
        var revision = await db.TenantAccessStates.AsNoTracking().Select(x => x.Revision).SingleAsync(cancellationToken);
        var member = await (from membership in db.Memberships.AsNoTracking()
            where membership.ActorId == request.ActorId
            join actor in Actors() on membership.ActorId equals actor.ActorId
            select new { membership.Role, membership.DisplayName, actor.Kind })
            .SingleOrDefaultAsync(cancellationToken) ?? throw new OperationFailure(FailureCode.NotFound, "The tenant member does not exist.");
        var baseRole = await db.Tenants.AsNoTracking().Select(x => x.BaseRepositoryRole).SingleAsync(cancellationToken);
        var user = member.Kind == ActorKind.User;
        var sources = new List<RepositoryAccessSource>();
        if (user && member.Role == MembershipRole.Administrator)
            sources.Add(new() { Kind = RepositoryAccessSourceKind.Administrator, RepositoryRole = AccessRepositoryRole.Admin });
        if (user && baseRole == BaseRepositoryRole.Reader)
            sources.Add(new() { Kind = RepositoryAccessSourceKind.BaseRole, RepositoryRole = AccessRepositoryRole.Reader });
        sources.AddRange((await db.RepositoryActorGrants.AsNoTracking()
                .Where(x => x.TenantId == tenant && x.RepositoryId == request.RepositoryId && x.ActorId == request.ActorId)
                .Select(x => x.Role).OrderBy(x => x).ToListAsync(cancellationToken))
            .Select(role => new RepositoryAccessSource { Kind = RepositoryAccessSourceKind.Direct, RepositoryRole = (AccessRepositoryRole)role }));
        sources.AddRange((await db.ActorGrants.AsNoTracking().Where(x => x.ActorId == request.ActorId && RepositoryTenantRoles.Contains(x.Role))
                .Select(x => x.Role).OrderBy(x => x).ToListAsync(cancellationToken))
            .Select(role => new RepositoryAccessSource { Kind = RepositoryAccessSourceKind.TenantRole, TenantRole = (AccessTenantRole)role }));
        var groups = db.GroupMembers.AsNoTracking().Where(x => x.ActorId == request.ActorId).Select(x => x.Group);
        var groupGrants = await (from @group in groups
            join grant in db.RepositoryGroupGrants.AsNoTracking() on @group.GroupId equals grant.GroupId
            where grant.TenantId == tenant && grant.RepositoryId == request.RepositoryId
            select new { @group.GroupId, @group.Name, grant.Role }).ToListAsync(cancellationToken);
        var groupRoles = await (from @group in groups
            join grant in db.GroupGrants.AsNoTracking() on @group.GroupId equals grant.GroupId
            where RepositoryTenantRoles.Contains(grant.Role)
            select new { @group.GroupId, @group.Name, grant.Role }).ToListAsync(cancellationToken);
        sources.AddRange(groupGrants.OrderBy(x => x.Name.ToLowerInvariant(), StringComparer.Ordinal).ThenBy(x => x.GroupId).ThenBy(x => x.Role)
            .Select(x => new RepositoryAccessSource { Kind = RepositoryAccessSourceKind.Group, RepositoryRole = (AccessRepositoryRole)x.Role,
                Group = new() { Kind = RepositoryBindingSubjectKind.Group, Id = x.GroupId, Name = x.Name } }));
        sources.AddRange(groupRoles.OrderBy(x => x.Name.ToLowerInvariant(), StringComparer.Ordinal).ThenBy(x => x.GroupId).ThenBy(x => x.Role)
            .Select(x => new RepositoryAccessSource { Kind = RepositoryAccessSourceKind.GroupTenantRole, TenantRole = (AccessTenantRole)x.Role,
                Group = new() { Kind = RepositoryBindingSubjectKind.Group, Id = x.GroupId, Name = x.Name } }));
        return new()
        {
            Member = new() { Kind = user ? RepositoryBindingSubjectKind.User : RepositoryBindingSubjectKind.ServiceAccount, Id = request.ActorId,
                Name = member.DisplayName },
            Status = (await MemberStatuses.OfAsync(db, db.Memberships.AsNoTracking().Where(x => x.ActorId == request.ActorId), cancellationToken))[request.ActorId],
            Sources = sources, AccessRevision = revision
        };
    }

    private IQueryable<Actor> Actors() => db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking();

    private static IQueryable<Row> Ordered(IQueryable<Row> rows) =>
        rows.OrderBy(x => x.Name == null).ThenBy(x => x.Name!.ToLower()).ThenBy(x => x.Id).ThenBy(x => x.Role);

    private sealed record Row
    {
        public required RepositoryBindingSubjectKind Kind { get; init; }
        public required Guid Id { get; init; }
        public string? Name { get; init; }
        public required int Role { get; init; }
        public RepositoryBindingSubject Subject() => new() { Kind = Kind, Id = Id, Name = Name };
    }
}
