using Corfedo.Contracts.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Repositories = Corfedo.Contracts.Repositories;
using Search = Corfedo.Contracts.Search;

namespace Corfedo.Channel.Api;

// Saved context endpoints: the caller's and the workspace's contexts, one context with its repositories, create, change and delete.
public static partial class ApiEndpoints
{
    private static void MapContexts(RouteGroupBuilder group)
    {
        group.MapGet("/contexts", ListContexts).WithName("listContexts").Produces<SavedContextList>();
        group.MapPost("/contexts", CreateContext).WithName("createContext").Accepts<CreateSavedContext>("application/json", "*/*").Produces<SavedContext>(201);
        group.MapGet("/contexts/{contextId:guid}", GetContext).WithName("getContext").Produces<SavedContextDetail>();
        group.MapPatch("/contexts/{contextId:guid}", ChangeContext).WithName("changeContext").Accepts<ChangeSavedContext>("application/json", "*/*")
            .Produces<SavedContext>();
        group.MapDelete("/contexts/{contextId:guid}", DeleteContext).WithName("deleteContext").Produces(204);
    }

    private static async Task<IResult> ListContexts(HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct)
    {
        OnlyQuery(http);
        var result = await gateway.InvokeAsync(new Repositories.ListSavedContextsRequest(), Authority(http), ct);
        return Results.Json(new SavedContextList { Contexts = [.. result.Contexts.Select(ApiMapping.ToPublic)] }, ApiJson.Options);
    }

    private static async Task<IResult> GetContext(Guid contextId, HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct)
    {
        OnlyQuery(http);
        var result = await gateway.InvokeAsync(new Repositories.GetSavedContextRequest { ContextId = contextId }, Authority(http), ct);
        return Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
    }

    private static async Task<IResult> CreateContext(HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct)
    {
        OnlyQuery(http);
        var request = await ReadAsync<CreateSavedContext>(http, ct);
        var result = await gateway.InvokeAsync(new Repositories.CreateSavedContextRequest
        {
            Name = request.Name, Description = request.Description, Owner = ApiMapping.ToApplication(request.Owner),
            RepositoryIds = await RepositoryIdsAsync(http, gateway, request.Repositories, ct)
        }, Authority(http), ct);
        return Results.Json(ApiMapping.ToPublic(result.Context), ApiJson.Options, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> ChangeContext(Guid contextId, HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct)
    {
        OnlyQuery(http);
        var request = await ReadAsync<ChangeSavedContext>(http, ct);
        var result = await gateway.InvokeAsync(new Repositories.ChangeSavedContextRequest
        {
            ContextId = contextId, Revision = ApiNumbers.Int64(request.Revision), Name = request.Name, Description = request.Description,
            Add = await RepositoryIdsAsync(http, gateway, request.Add, ct), Remove = await RepositoryIdsAsync(http, gateway, request.Remove, ct),
            RemoveInaccessible = request.RemoveInaccessible ?? false
        }, Authority(http), ct);
        return Results.Json(ApiMapping.ToPublic(result.Context), ApiJson.Options);
    }

    private static async Task<IResult> DeleteContext(Guid contextId, HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct)
    {
        OnlyQuery(http, "revision");
        var revision = http.Request.Query["revision"].FirstOrDefault() ?? throw ApiNumbers.Invalid();
        await gateway.InvokeAsync(new Repositories.DeleteSavedContextRequest { ContextId = contextId, Revision = ApiNumbers.Int64(revision) }, Authority(http), ct);
        return Results.NoContent();
    }

    // Repositories by ID or by name, resolved with the shared name matcher. Membership is static, so globs and patterns are rejected.
    private static async Task<long[]> RepositoryIdsAsync(HttpContext http, IGateway gateway, IReadOnlyList<RepositorySelector>? selectors, CancellationToken ct)
    {
        if (selectors is null || selectors.Count == 0) return [];
        var ids = new List<long>();
        var names = new List<Search.RepositorySelector>();
        foreach (var selector in selectors)
        {
            if (selector is RepositoryIdSelector id) ids.Add(ApiNumbers.Int64(id.RepositoryId));
            else if (selector is RepositoryNameSelector name) names.Add(ApiMapping.ToApplication(name));
            else throw ApiNumbers.Invalid();
        }
        if (names.Count > 0)
        {
            var resolved = await gateway.InvokeAsync(new Repositories.ResolveRepositoriesRequest { Selection = names }, Authority(http), ct);
            ids.AddRange(resolved.Selection.Select(x => x.RepositoryId));
        }
        return [.. ids.Distinct()];
    }
}
