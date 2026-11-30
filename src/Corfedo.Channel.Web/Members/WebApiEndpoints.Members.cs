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
    // Member reads: the searchable list, one member and a member's repository access.
    private static void MapMembers(RouteGroupBuilder secured)
    {
        secured.MapGet("/members", Members).WithName("browserMembers");
        secured.MapGet("/members/{actorId:guid}", Member).WithName("browserMember");
        secured.MapGet("/members/{actorId:guid}/repository-access", MemberRepositoryAccess).WithName("browserMemberRepositoryAccess");
    }

    // removed=true lists removed members whose suspension keeps them out.
    private static async Task<Ok<BrowserMemberPage>> Members([FromQuery(Name = "q")] string? query, BrowserMemberRole? role, BrowserMemberStatus? status,
        BrowserMemberKind? kind, Guid? groupId, bool? removed, string? cursor, int? limit, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListMembersRequest
        {
            Query = query, Role = role is { } r ? BrowserMapping.Role(r) : null, Status = status is { } s ? BrowserMapping.Status(s) : null,
            Kind = kind is { } k ? (AccessMemberKind)k : null, GroupId = groupId, Removed = removed == true, Cursor = cursor, Limit = limit ?? 50
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserMemberPage { AccessRevision = BrowserMapping.Revision(result.AccessRevision), NextCursor = result.NextCursor,
            Members = result.Members.Select(BrowserMemberOf).ToArray() });
    }

    private static async Task<Ok<BrowserMemberDetail>> Member(Guid actorId, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetMemberRequest { ActorId = actorId }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserMemberDetail
        {
            Member = BrowserMemberOf(result.Member), AccessRevision = BrowserMapping.Revision(result.AccessRevision),
            TenantRoles = result.TenantRoles.Select(x => new BrowserMemberTenantRole { Role = GroupRole(x.Role),
                Group = x.Group is { } g ? new() { GroupId = g.GroupId, Name = g.Name } : null }).ToArray()
        });
    }

    private static async Task<Ok<BrowserMemberRepositoryAccessPage>> MemberRepositoryAccess(Guid actorId, [FromQuery(Name = "q")] string? query, string? cursor,
        int? limit, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListMemberRepositoryAccessRequest { ActorId = actorId, Query = query, Cursor = cursor, Limit = limit ?? 50 },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserMemberRepositoryAccessPage
        {
            Status = BrowserMapping.Status(result.Status), Everywhere = result.Everywhere.Select(AccessSource).ToArray(),
            Repositories = result.Repositories.Select(x => new BrowserMemberRepositoryAccess { RepositoryId = BrowserMapping.Revision(x.RepositoryId),
                Name = x.Name, Sources = x.Sources.Select(AccessSource).ToArray() }).ToArray(),
            HiddenRepositoryCount = result.HiddenRepositoryCount, NextCursor = result.NextCursor, AccessRevision = BrowserMapping.Revision(result.AccessRevision)
        });
    }

    private static BrowserMember BrowserMemberOf(MemberSummary x) => new()
    {
        ActorId = x.ActorId, DisplayName = x.DisplayName, IsServiceAccount = x.IsServiceAccount, Status = BrowserMapping.Status(x.Status),
        Role = BrowserMapping.Role(x.Role), PersonalApiKeys = (BrowserPersonalApiKeyOverride)x.PersonalApiKeys,
        Email = x.Email, SignInConnectionName = x.SignInConnectionName, LastSignInAt = x.LastSignInAt,
        Groups = x.Groups.Select(g => new BrowserMemberGroup { GroupId = g.GroupId, Name = g.Name, Source = (BrowserGroupSource)g.Source }).ToArray(), RemovedAt = x.RemovedAt,
        ManagingDirectory = x.ManagingDirectory is { } directory ? BrowserMapping.Directory(directory) : null
    };
}
