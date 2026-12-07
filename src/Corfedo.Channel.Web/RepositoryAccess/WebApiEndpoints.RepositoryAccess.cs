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
    // Repository access routes: a repository's bindings and sources, binding changes, the users and groups to add, one member's explanation
    // and the base role.
    private static void MapRepositoryAccess(RouteGroupBuilder secured)
    {
        secured.MapGet("/repositories/{repositoryId}/access", RepositoryAccess).WithName("browserRepositoryAccess");
        secured.MapPost("/repositories/{repositoryId}/access", ChangeRepositoryAccess).WithName("browserChangeRepositoryAccess");
        secured.MapGet("/repositories/{repositoryId}/access/candidates", RepositoryCandidates).WithName("browserRepositoryCandidates");
        secured.MapGet("/repositories/{repositoryId}/access/{actorId:guid}", ExplainRepositoryAccess).WithName("browserExplainRepositoryAccess");
        secured.MapPost("/settings/base-repository-role", SetBaseRepositoryRole).WithName("browserSetBaseRepositoryRole");
    }

    private static async Task<Ok<BrowserRepositoryAccess>> RepositoryAccess(string repositoryId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetRepositoryAccessRequest { RepositoryId = BrowserMapping.Revision(repositoryId) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserRepositoryAccess
        {
            RepositoryId = BrowserMapping.Revision(result.RepositoryId), AccessRevision = BrowserMapping.Revision(result.AccessRevision),
            Bindings = result.Bindings.Select(x => new BrowserRepositoryBinding { Subject = AccessSubject(x.Subject), Role = GroupRepositoryRole(x.Role) }).ToArray(),
            BindingCount = result.BindingCount,
            TenantRoleBindings = result.TenantRoleBindings.Select(x => new BrowserRepositoryTenantRoleBinding { Subject = AccessSubject(x.Subject), Role = GroupRole(x.Role) }).ToArray(),
            TenantRoleBindingCount = result.TenantRoleBindingCount, AdministratorCount = result.AdministratorCount,
            BaseRole = (BrowserBaseRepositoryRole)result.BaseRole
        });
    }

    private static async Task<Ok<BrowserRepositoryAccessChanged>> ChangeRepositoryAccess(string repositoryId, BrowserRepositoryAccessChange request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeRepositoryAccessRequest
        {
            RepositoryId = BrowserMapping.Revision(repositoryId), Add = request.Add.Select(BindingChange).ToArray(), Remove = request.Remove.Select(BindingChange).ToArray(),
            ExpectedAccessRevision = BrowserMapping.Revision(request.ExpectedAccessRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserRepositoryAccessChanged { RepositoryId = BrowserMapping.Revision(result.RepositoryId),
            AccessRevision = BrowserMapping.Revision(result.AccessRevision) });
    }

    // Omitted kinds search users and groups.
    private static async Task<Ok<BrowserDirectoryPage>> RepositoryCandidates(string repositoryId, [FromQuery(Name = "q")] string? query,
        [FromQuery(Name = "kind")] BrowserDirectoryKind[]? kinds, string? cursor, int? limit, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var page = await gateway.InvokeAsync(new SearchRepositoryCandidatesRequest
        {
            RepositoryId = BrowserMapping.Revision(repositoryId), Query = query, Kinds = DirectoryKindsOf(kinds, SearchRepositoryCandidatesRequest.Candidates),
            Cursor = cursor, Limit = limit ?? 50
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(DirectoryPage(page.Entries, page.NextCursor));
    }

    private static async Task<Ok<BrowserRepositoryAccessExplanation>> ExplainRepositoryAccess(string repositoryId, Guid actorId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ExplainRepositoryAccessRequest { RepositoryId = BrowserMapping.Revision(repositoryId), ActorId = actorId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserRepositoryAccessExplanation
        {
            Member = AccessSubject(result.Member), Status = BrowserMapping.Status(result.Status), AccessRevision = BrowserMapping.Revision(result.AccessRevision),
            Sources = result.Sources.Select(AccessSource).ToArray()
        });
    }

    private static BrowserAccessSource AccessSource(RepositoryAccessSource source) => new()
    {
        Kind = (BrowserAccessSourceKind)source.Kind, RepositoryRole = source.RepositoryRole is { } repository ? GroupRepositoryRole(repository) : null,
        TenantRole = source.TenantRole is { } tenant ? GroupRole(tenant) : null, Group = source.Group is { } group ? AccessSubject(group) : null
    };

    private static async Task<Ok<BrowserBaseRepositoryRoleChanged>> SetBaseRepositoryRole(BrowserBaseRepositoryRoleSet request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetBaseRepositoryRoleRequest { Role = (AccessBaseRepositoryRole)request.Role,
            ExpectedAccessRevision = BrowserMapping.Revision(request.ExpectedAccessRevision) }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserBaseRepositoryRoleChanged { Role = (BrowserBaseRepositoryRole)result.Role,
            AccessRevision = BrowserMapping.Revision(result.AccessRevision) });
    }

    private static BrowserAccessSubject AccessSubject(RepositoryBindingSubject subject) => new()
        { Kind = (BrowserAccessSubjectKind)subject.Kind, Id = subject.Id, Name = subject.Name };

    private static RepositoryBindingChange BindingChange(BrowserRepositoryBindingChange change) => new()
    {
        Kind = change.Kind switch
        {
            BrowserAccessSubjectKind.User => RepositoryBindingSubjectKind.User, BrowserAccessSubjectKind.Group => RepositoryBindingSubjectKind.Group,
            _ => throw new OperationFailure(FailureCode.InvalidArgument, "Direct repository access names people or groups.")
        },
        Id = change.Id,
        Role = change.Role switch
        {
            BrowserGroupRepositoryRole.Reader => AccessRepositoryRole.Reader, BrowserGroupRepositoryRole.Admin => AccessRepositoryRole.Admin,
            BrowserGroupRepositoryRole.Maintainer => AccessRepositoryRole.Maintainer, BrowserGroupRepositoryRole.Triage => AccessRepositoryRole.Triage,
            BrowserGroupRepositoryRole.SecurityReader => AccessRepositoryRole.SecurityReader,
            _ => throw new OperationFailure(FailureCode.InvalidArgument, "Unsupported repository role.")
        }
    };
}
