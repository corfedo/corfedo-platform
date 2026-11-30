using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

public static partial class WebApiEndpoints
{
    // Saved context routes: the caller's and the workspace contexts, one context with its repositories, create, change and delete.
    private static void MapContexts(RouteGroupBuilder secured)
    {
        secured.MapGet("/contexts", Contexts).WithName("browserContexts");
        secured.MapPost("/contexts", CreateContext).WithName("browserCreateContext");
        secured.MapGet("/contexts/{contextId:guid}", Context).WithName("browserContext");
        secured.MapPost("/contexts/{contextId:guid}", ChangeContext).WithName("browserChangeContext");
        secured.MapPost("/contexts/{contextId:guid}/delete", DeleteContext).WithName("browserDeleteContext");
    }

    private static async Task<Ok<BrowserContextList>> Contexts(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListSavedContextsRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserContextList { Contexts = result.Contexts.Select(ContextSummary).ToArray() });
    }

    private static async Task<Ok<BrowserContext>> Context(Guid contextId, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetSavedContextRequest { ContextId = contextId }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserContext
        {
            Context = ContextSummary(result.Context),
            Repositories = result.Repositories.Select(x => new BrowserContextRepository { RepositoryId = BrowserMapping.Revision(x.RepositoryId), Name = x.Name,
                Provider = x.Provider, ForgeHost = x.ForgeHost, Status = BrowserSearchMapping.As<BrowserRepositoryStatus>(x.Status) }).ToArray()
        });
    }

    private static async Task<Created<BrowserContextSummary>> CreateContext(BrowserContextCreate request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CreateSavedContextRequest
        {
            Name = request.Name, Description = request.Description, Owner = BrowserSearchMapping.Input<SavedContextOwner>(request.Owner),
            RepositoryIds = request.RepositoryIds.Select(BrowserMapping.RepositoryId).ToArray()
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Created($"/web-api/contexts/{result.Context.ContextId}", ContextSummary(result.Context));
    }

    private static async Task<Ok<BrowserContextSummary>> ChangeContext(Guid contextId, BrowserContextChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeSavedContextRequest
        {
            ContextId = contextId, Revision = BrowserMapping.Revision(request.Revision), Name = request.Name, Description = request.Description,
            Add = request.Add.Select(BrowserMapping.RepositoryId).ToArray(), Remove = request.Remove.Select(BrowserMapping.RepositoryId).ToArray(),
            RemoveInaccessible = request.RemoveInaccessible
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(ContextSummary(result.Context));
    }

    private static async Task<NoContent> DeleteContext(Guid contextId, BrowserContextDelete request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        await gateway.InvokeAsync(new DeleteSavedContextRequest { ContextId = contextId, Revision = BrowserMapping.Revision(request.Revision) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.NoContent();
    }

    internal static BrowserContextSummary ContextSummary(SavedContextSummary x) => new()
    {
        ContextId = x.ContextId, Name = x.Name, Description = x.Description, Owner = BrowserSearchMapping.As<BrowserContextOwner>(x.Owner),
        Revision = BrowserMapping.Revision(x.Revision), CreatedAt = x.CreatedAt, ChangedAt = x.ChangedAt, RepositoryCount = x.RepositoryCount,
        InaccessibleCount = x.InaccessibleCount, Manageable = x.Manageable
    };
}
