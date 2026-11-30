using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

public static partial class WebApiEndpoints
{
    // Group routes: listing, members, membership source, tenant roles, repository roles, create, change and delete.
    private static void MapGroups(RouteGroupBuilder secured)
    {
        secured.MapGet("/groups", Groups).WithName("browserGroups");
        secured.MapPost("/groups", CreateGroup).WithName("browserCreateGroup");
        secured.MapGet("/groups/{groupId:guid}", Group).WithName("browserGroup");
        secured.MapPost("/groups/{groupId:guid}", ChangeGroup).WithName("browserChangeGroup");
        secured.MapGet("/groups/{groupId:guid}/members", GroupMembers).WithName("browserGroupMembers");
        secured.MapPost("/groups/{groupId:guid}/members", ChangeGroupMembers).WithName("browserChangeGroupMembers");
        secured.MapPost("/groups/{groupId:guid}/source", ChangeGroupSource).WithName("browserChangeGroupSource");
        secured.MapPost("/groups/{groupId:guid}/roles", SetGroupRoles).WithName("browserSetGroupRoles");
        secured.MapPost("/groups/{groupId:guid}/repositories", ChangeGroupRepositories).WithName("browserChangeGroupRepositories");
        secured.MapPost("/groups/{groupId:guid}/delete", DeleteGroup).WithName("browserDeleteGroup");
    }

    private static async Task<Ok<BrowserGroupPage>> Groups([FromQuery(Name = "q")] string? query, string? cursor, int? limit,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var page = await gateway.InvokeAsync(new ListGroupsRequest { Query = query, Cursor = cursor, Limit = limit ?? 50 },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserGroupPage { Groups = page.Groups.Select(GroupSummary).ToArray(), NextCursor = page.NextCursor });
    }

    private static async Task<Ok<BrowserGroup>> Group(Guid groupId, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetGroupRequest { GroupId = groupId }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserGroup { Group = GroupSummary(result.Group), TenantRoles = result.TenantRoles.Select(GroupRole).ToArray(),
            RepositoryBindings = result.RepositoryBindings.Select(x => new BrowserGroupRepositoryBinding { RepositoryId = BrowserMapping.Revision(x.RepositoryId),
                Name = x.Name, Role = GroupRepositoryRole(x.Role) }).ToArray(),
            HiddenRepositoryBindingCount = result.HiddenRepositoryBindingCount, AccessRevision = BrowserMapping.Revision(result.AccessRevision),
            ClaimValues = result.ClaimValues,
            Handover = result.Handover is { } handover
                ? new() { Directory = BrowserMapping.Directory(handover.Directory), Match = (BrowserScimHandoverMatch)handover.Match, CreatedAt = handover.CreatedAt } : null });
    }

    private static async Task<Ok<BrowserGroupMemberPage>> GroupMembers(Guid groupId, [FromQuery(Name = "q")] string? query, string? cursor,
        int? limit, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var page = await gateway.InvokeAsync(new ListGroupMembersRequest { GroupId = groupId, Query = query, Cursor = cursor, Limit = limit ?? 50 },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserGroupMemberPage { Members = page.Members.Select(x => new BrowserGroupMember { ActorId = x.ActorId,
            Kind = (BrowserDirectoryKind)x.Kind, Name = x.Name, Status = BrowserMapping.Status(x.Status) }).ToArray(), NextCursor = page.NextCursor });
    }

    private static async Task<Created<BrowserGroupChanged>> CreateGroup(BrowserGroupCreate request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CreateGroupRequest { Name = request.Name, Description = request.Description, Claims = GroupClaims(request.Claims) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Created($"/web-api/groups/{result.GroupId}", GroupChanged(result.GroupId, result.Revision, result.AccessRevision));
    }

    private static async Task<Ok<BrowserGroupSourceChanged>> ChangeGroupSource(Guid groupId, BrowserGroupSourceChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeGroupSourceRequest { GroupId = groupId, Claims = GroupClaims(request.Claims),
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserGroupSourceChanged { GroupId = result.GroupId, Revision = BrowserMapping.Revision(result.Revision),
            AccessRevision = BrowserMapping.Revision(result.AccessRevision), RemovedMemberCount = result.RemovedMemberCount });
    }

    private static GroupClaimsSource? GroupClaims(BrowserGroupClaims? claims) => claims is null ? null
        : new() { ConnectionId = claims.ConnectionId, Values = claims.Values ?? throw new OperationFailure(FailureCode.InvalidArgument, "List the claim values.") };

    private static async Task<Ok<BrowserGroupChanged>> ChangeGroup(Guid groupId, BrowserGroupChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeGroupRequest { GroupId = groupId, Name = request.Name, Description = request.Description,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(GroupChanged(result.GroupId, result.Revision, result.AccessRevision));
    }

    private static async Task<Ok<BrowserGroupChanged>> ChangeGroupMembers(Guid groupId, BrowserGroupMembersChange request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeGroupMembersRequest { GroupId = groupId, Add = request.Add, Remove = request.Remove,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(GroupChanged(result.GroupId, result.Revision, result.AccessRevision));
    }

    private static async Task<Ok<BrowserGroupChanged>> SetGroupRoles(Guid groupId, BrowserGroupRolesSet request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetGroupRolesRequest { GroupId = groupId, Roles = request.Roles.Select(GroupRole).ToArray(),
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(GroupChanged(result.GroupId, result.Revision, result.AccessRevision));
    }

    private static async Task<Ok<BrowserGroupChanged>> ChangeGroupRepositories(Guid groupId, BrowserGroupRepositoriesChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        static GroupRepositoryChange Change(BrowserGroupRepositoryChange x) => new()
            { RepositoryId = BrowserMapping.RepositoryId(x.RepositoryId), Role = GroupRepositoryRole(x.Role) };
        var result = await gateway.InvokeAsync(new ChangeGroupRepositoriesRequest { GroupId = groupId, Add = request.Add.Select(Change).ToArray(),
            Remove = request.Remove.Select(Change).ToArray(), ExpectedAccessRevision = BrowserMapping.Revision(request.ExpectedAccessRevision) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(GroupChanged(result.GroupId, result.Revision, result.AccessRevision));
    }

    private static async Task<Ok<BrowserGroupDeleted>> DeleteGroup(Guid groupId, BrowserGroupDelete request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new DeleteGroupRequest { GroupId = groupId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserGroupDeleted { RemovedMemberCount = result.RemovedMemberCount, RemovedTenantRoleCount = result.RemovedTenantRoleCount,
            RemovedRepositoryBindingCount = result.RemovedRepositoryBindingCount, AccessRevision = BrowserMapping.Revision(result.AccessRevision) });
    }

    private static BrowserGroupSummary GroupSummary(GroupSummary group) => new() { GroupId = group.GroupId, Name = group.Name,
        Description = group.Description, MemberCount = group.MemberCount, Revision = BrowserMapping.Revision(group.Revision),
        TenantRoles = group.TenantRoles.Select(GroupRole).ToArray(), RepositoryCount = group.RepositoryCount,
        Source = (BrowserGroupSource)group.Source, SourceConnectionId = group.SourceConnectionId, SourceConnectionName = group.SourceConnectionName,
        SourceDirectory = group.SourceDirectory is { } directory ? BrowserMapping.Directory(directory) : null };

    private static BrowserGroupChanged GroupChanged(Guid groupId, long revision, long accessRevision) => new() { GroupId = groupId,
        Revision = BrowserMapping.Revision(revision), AccessRevision = BrowserMapping.Revision(accessRevision) };

    private static AccessTenantRole GroupRole(BrowserGroupTenantRole role) => role switch
    {
        BrowserGroupTenantRole.AccessManager => AccessTenantRole.AccessManager,
        BrowserGroupTenantRole.RepositoryAdministrator => AccessTenantRole.RepositoryAdministrator,
        BrowserGroupTenantRole.RepositoryReader => AccessTenantRole.RepositoryReader,
        BrowserGroupTenantRole.SecurityManager => AccessTenantRole.SecurityManager,
        BrowserGroupTenantRole.AiAdministrator => AccessTenantRole.AiAdministrator,
        BrowserGroupTenantRole.AuditReader => AccessTenantRole.AuditReader,
        BrowserGroupTenantRole.IntegrationAdministrator => AccessTenantRole.IntegrationAdministrator,
        _ => throw new OperationFailure(FailureCode.InvalidArgument, "Unsupported group tenant role.")
    };

    private static BrowserGroupTenantRole GroupRole(AccessTenantRole role) => role switch
    {
        AccessTenantRole.AccessManager => BrowserGroupTenantRole.AccessManager,
        AccessTenantRole.RepositoryAdministrator => BrowserGroupTenantRole.RepositoryAdministrator,
        AccessTenantRole.RepositoryReader => BrowserGroupTenantRole.RepositoryReader,
        AccessTenantRole.SecurityManager => BrowserGroupTenantRole.SecurityManager,
        AccessTenantRole.AiAdministrator => BrowserGroupTenantRole.AiAdministrator,
        AccessTenantRole.AuditReader => BrowserGroupTenantRole.AuditReader,
        AccessTenantRole.IntegrationAdministrator => BrowserGroupTenantRole.IntegrationAdministrator,
        _ => throw new InvalidOperationException("Unsupported group tenant role.")
    };

    private static BrowserGroupRepositoryRole GroupRepositoryRole(AccessRepositoryRole role) => role switch
    {
        AccessRepositoryRole.Reader => BrowserGroupRepositoryRole.Reader, AccessRepositoryRole.Admin => BrowserGroupRepositoryRole.Admin,
        AccessRepositoryRole.Maintainer => BrowserGroupRepositoryRole.Maintainer, AccessRepositoryRole.Triage => BrowserGroupRepositoryRole.Triage,
        AccessRepositoryRole.SecurityReader => BrowserGroupRepositoryRole.SecurityReader,
        _ => throw new InvalidOperationException("Unsupported repository role.")
    };

    private static AccessRepositoryRole GroupRepositoryRole(BrowserGroupRepositoryRole role) => role switch
    {
        BrowserGroupRepositoryRole.Reader => AccessRepositoryRole.Reader, BrowserGroupRepositoryRole.Admin => AccessRepositoryRole.Admin,
        BrowserGroupRepositoryRole.Maintainer => AccessRepositoryRole.Maintainer, BrowserGroupRepositoryRole.Triage => AccessRepositoryRole.Triage,
        BrowserGroupRepositoryRole.SecurityReader => AccessRepositoryRole.SecurityReader,
        _ => throw new OperationFailure(FailureCode.InvalidArgument, "Unsupported repository role.")
    };
}
