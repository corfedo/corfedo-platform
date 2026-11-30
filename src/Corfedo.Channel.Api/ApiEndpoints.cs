using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Api;

public static partial class ApiEndpoints
{
    internal const int MaximumRequestBytes = 256 * 1024;

    /// <summary>
    /// Rejects, rather than redirects, every <c>/api/v1</c> request whose effective scheme is not HTTPS, labelled or anonymous: a redirect would
    /// send a credential over the plaintext hop first. Place it after trusted forwarding, which sets the effective scheme.
    /// </summary>
    internal static IApplicationBuilder RequirePublicApiHttps(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        if (!http.Request.IsHttps && http.Request.Path.StartsWithSegments("/api/v1"))
        {
            http.Response.Headers.CacheControl = "no-store";
            await ApiErrors.Failure(http, ApiErrors.HttpsRequired).ExecuteAsync(http);
            return;
        }
        await next(http);
    });

    // The label requests admission on the Api channel before any handler runs; generation maps this same catalogue without starting product
    // services.
    internal static RouteGroupBuilder MapPublicApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1").WithGroupName("api-v1").WithMetadata(new ChannelAdmission { Channel = InvocationChannel.Api });
        foreach (var status in new[] { 400, 401, 403, 404, 409, 410, 413, 415, 429, 500, 503, 504 })
            group.WithMetadata(new ProducesResponseTypeAttribute(typeof(ApiFailure), status, "application/json"));
        group.MapGet("/connection", (HttpContext http) =>
        {
            OnlyQuery(http);
            var caller = Authority(http);
            var current = http.Features.Get<ClientAdmissionInfo>() ?? throw new InvalidOperationException("Client admission information is required.");
            return Results.Json(new ConnectionInfo
            {
                TenantId = caller.TenantId, ActorId = caller.ActorId,
                ClientConnectionId = current.ClientConnectionId, ClientId = current.ClientId, Resource = current.Resource,
                Kind = current.Kind, ActorKind = current.ActorKind, Label = current.Label, DpopBound = current.DpopBound,
                Permissions = new() { Repository = PermissionNames.Of(caller.Permissions.Repository), Tenant = PermissionNames.Of(caller.Permissions.Tenant) },
                RepositorySelection = new() { Mode = (ConnectionSelectionMode)caller.Selection.Repositories.Mode, Count = caller.Selection.Repositories.Ids.Count },
                ExpiresAt = current.ExpiresAt
            }, ApiJson.Options);
        }).WithName("getConnection").Produces<ConnectionInfo>();
        group.MapGet("/repositories", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http, "limit", "cursor");
            var limit = http.Request.Query["limit"].FirstOrDefault();
            if (limit is not null && (!int.TryParse(limit, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) || parsed.ToString(System.Globalization.CultureInfo.InvariantCulture) != limit))
                throw ApiNumbers.Invalid();
            var result = await gateway.InvokeAsync(new Corfedo.Contracts.Repositories.ListRepositoriesRequest
            { Limit = limit is null ? 25 : int.Parse(limit, System.Globalization.CultureInfo.InvariantCulture),
                Cursor = http.Request.Query["cursor"].FirstOrDefault() }, Authority(http), ct);
            return Results.Json(new RepositoryPage { Repositories = result.Repositories.Select(item => new Repository
                { RepositoryId = ApiNumbers.Format(item.RepositoryId), Name = item.Name, Revision = item.Revision,
                    CommittedAt = item.CommittedAt }).ToArray(),
                NextCursor = result.NextCursor }, ApiJson.Options);
        }).WithName("listRepositories").Produces<RepositoryPage>();
        group.MapPost("/scope/lookup", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            var request = await ReadAsync<LookupScopeNames>(http, ct);
            var result = await gateway.InvokeAsync(ApiMapping.ToApplication(request), Authority(http), ct);
            return Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
        }).WithName("lookupScope").Accepts<LookupScopeNames>("application/json", "*/*").Produces<ScopeNameSuggestions>();
        group.MapPost("/search", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            var request = await ReadAsync<SearchCode>(http, ct);
            try
            {
                var result = (await gateway.InvokeAsync(ApiMapping.ToApplication(request), Authority(http), ct)).Page;
                return Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
            }
            catch (OperationFailure failure) when (failure.Code == FailureCode.InvalidArgument) { return ApiErrors.Explained(http, failure); }
        }).WithName("searchCode").Accepts<SearchCode>("application/json", "*/*").Produces<CodeSearchPage>();
        group.MapPost("/code/file", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            var request = await ReadAsync<ReadCodeFile>(http, ct);
            var result = await gateway.InvokeAsync(ApiMapping.ToApplication(request), Authority(http), ct);
            return Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
        }).WithName("readFile").Accepts<ReadCodeFile>("application/json", "*/*").Produces<CodeFileResult>();
        group.MapPost("/code/tree", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            var request = await ReadAsync<ListCodeTree>(http, ct);
            var result = await gateway.InvokeAsync(ApiMapping.ToApplication(request), Authority(http), ct);
            return Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
        }).WithName("listTree").Accepts<ListCodeTree>("application/json", "*/*").Produces<CodeTreePage>();
        group.MapPost("/code/symbols", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            var request = await ReadAsync<ListCodeSymbols>(http, ct);
            var result = await gateway.InvokeAsync(ApiMapping.ToApplication(request), Authority(http), ct);
            return Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
        }).WithName("listFileSymbols").Accepts<ListCodeSymbols>("application/json", "*/*").Produces<CodeSymbolPage>();
        group.MapPost("/code/chunks", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            var request = await ReadAsync<ReadCodeChunks>(http, ct);
            var result = await gateway.InvokeAsync(ApiMapping.ToApplication(request), Authority(http), ct);
            return Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
        }).WithName("readChunks").Accepts<ReadCodeChunks>("application/json", "*/*").Produces<CodeChunkResult>();
        group.MapPost("/symbols/lookup", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            var request = await ReadAsync<LookupCodeSymbols>(http, ct);
            var result = await gateway.InvokeAsync(ApiMapping.ToApplication(request), Authority(http), ct);
            return Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
        }).WithName("lookupSymbols").Accepts<LookupCodeSymbols>("application/json", "*/*").Produces<CodeSymbolLookupPage>();
        group.MapPost("/completions", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            var request = await ReadAsync<CompleteCode>(http, ct);
            var result = await gateway.InvokeAsync(ApiMapping.ToApplication(request), Authority(http), ct);
            return Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
        }).WithName("completeCode").Accepts<CompleteCode>("application/json", "*/*").Produces<CodeCompletions>();
        MapDependencyReads(group);
        MapSecurityReads(group);
        MapContexts(group);
        MapAi(group);
        return group;
    }

    /// <summary>
    /// The workspace's issuer and API resource. An alias host names the canonical host's, so clients configured with a previous
    /// host sign in and request tokens where issuance is served while their API calls keep using the alias.
    /// </summary>
    internal static IEndpointConventionBuilder MapAuthenticationDiscovery(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/v1/authentication", (HttpContext http) =>
        {
            OnlyQuery(http);
            if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
                throw ApiNumbers.Invalid();
            var origin = http.Features.Get<Corfedo.Contracts.Hosting.RequestHost>()?.CanonicalOrigin
                ?? throw new InvalidOperationException("Authentication discovery is served on workspace hosts.");
            return Results.Json(new { issuer = Corfedo.Contracts.Hosting.WorkspaceResources.Issuer(origin).AbsoluteUri,
                resource = Corfedo.Contracts.Hosting.WorkspaceResources.Api(origin).AbsoluteUri,
                dpop = new { algs = new[] { "ES256" } } }, ApiJson.Options);
        }).WithName("discoverAuthentication").WithMetadata(Corfedo.Contracts.Hosting.AnonymousEndpoint.Instance).AllowAnonymous().ExcludeFromDescription();

    private static InvocationAuthority Authority(HttpContext http) =>
        http.Features.Get<InvocationAuthority>() ?? throw new InvalidOperationException("Client admission is required.");

    private static async Task<T> ReadAsync<T>(HttpContext http, CancellationToken ct, int maximumBytes = MaximumRequestBytes) where T : class
    {
        if (maximumBytes > MaximumRequestBytes && http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body)
            body.MaxRequestBodySize = maximumBytes;
        if (http.Request.ContentLength > maximumBytes) throw new BadHttpRequestException("Request too large.", 413);
        if (!http.Request.HasJsonContentType()) throw new BadHttpRequestException("JSON is required.", 415);
        return await http.Request.ReadFromJsonAsync<T>(ApiJson.Options, ct) ?? throw ApiNumbers.Invalid();
    }

    private static void OnlyQuery(HttpContext http, params string[] allowed)
    {
        if (http.Request.Query.Any(item => !allowed.Contains(item.Key, StringComparer.Ordinal) || item.Value.Count != 1))
            throw ApiNumbers.Invalid();
    }
}
