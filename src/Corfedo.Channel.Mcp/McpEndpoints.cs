using System.Text.Json;
using Corfedo.Channel.Mcp.Ai;
using Corfedo.Channel.Mcp.Instructions;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Corfedo.Channel.Mcp;

public static class McpEndpoints
{
    public const int MaximumRequestBytes = 256 * 1024;
    public const string Path = "/mcp";
    public const string MetadataPrefix = "/.well-known/oauth-protected-resource";
    /// <summary>
    /// The scopes an MCP connection requests, named in the 401 challenge and advertised in the protected resource metadata: code, dependency
    /// and security read and Corfedo AI. MCP clients request the challenge's scopes, and the person consents to each and can clear it.
    /// </summary>
    public static readonly string[] Scopes =
        [ClientScopes.RepositoriesCodeRead, ClientScopes.RepositoriesDependenciesRead, ClientScopes.AiInvoke, ClientScopes.RepositoriesSecurityRead];

    /// <summary>
    /// Corfedo's square icon (corfedo-assets/branding/favicon.svg) as a data URI, so that clients show it without fetching from the
    /// deployment.
    /// </summary>
    internal const string Icon = "data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHdpZHRoPSI2NCIgaGVpZ2h0PSI2NCIgdmlld0JveD0iMCAwIDY0IDY0IiByb2xlPSJpbWciIGFyaWEtbGFiZWw9IkNvcmZlZG8gRm9yZ2UgQyDigJQgbWluZXJhbC1vbi1nYXJuZXQg4oCUIGZhdmljb24iPjx0aXRsZT5Db3JmZWRvIEZvcmdlIEMg4oCUIG1pbmVyYWwtb24tZ2FybmV0IOKAlCBmYXZpY29uPC90aXRsZT48cmVjdCB3aWR0aD0iNjQiIGhlaWdodD0iNjQiIGZpbGw9IiM3ODNCNTYiLz48cGF0aCBmaWxsPSIjRjdGN0YyIiBkPSJNNTAgMTRIMjRDMTQuMSAxNCA2IDIyLjEgNiAzMnM4LjEgMTggMTggMThoMjZ2LThIMjRjLTUuNSAwLTEwLTQuNS0xMC0xMHM0LjUtMTAgMTAtMTBoMThsOC04WiIgdHJhbnNmb3JtPSJ0cmFuc2xhdGUoLTEuMDkwOTA5IC01LjgxODE4Mikgc2NhbGUoMS4xODE4MTgpIi8+PC9zdmc+Cg==";

    /// <summary>
    /// Registers the MCP server and the MCP SDK authentication scheme. The scheme only challenges, naming the protected-resource metadata
    /// document, and serves that document per workspace host; channel admission authenticates the bearer token.
    /// </summary>
    internal static IServiceCollection AddCorfedoMcp(this IServiceCollection services)
    {
        services.AddAuthentication().AddMcp(mcp =>
        {
            // Relative: each workspace host publishes its own protected-resource metadata and names its own issuer.
            mcp.ResourceMetadataUri = new Uri(MetadataPrefix + "/" + WorkspaceResources.McpPath, UriKind.Relative);
            mcp.ResourceMetadata = new() { ScopesSupported = [.. Scopes], ResourceName = "Corfedo MCP" };
            mcp.Events.OnResourceMetadataRequest = async context =>
            {
                // Rejected, not redirected, like every OAuth document and bearer request: the effective scheme is the one trusted
                // forwarding applied.
                if (!context.HttpContext.Request.IsHttps)
                {
                    context.HandleResponse();
                    await McpTransport.WriteFailureAsync(context.HttpContext, McpTransport.HttpsRequired, StatusCodes.Status400BadRequest);
                    return;
                }
                if (context.HttpContext.Features.Get<RequestHost>() is not { IsWorkspace: true } host)
                {
                    context.HandleResponse();
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                context.ResourceMetadata!.Resource = WorkspaceResources.Mcp(host.Origin).AbsoluteUri;
                context.ResourceMetadata.AuthorizationServers = [WorkspaceResources.Issuer(host.Origin).AbsoluteUri];
            };
        });
        services.AddHttpContextAccessor();
        services.AddMcpServer(options =>
        {
            options.ServerInfo = new()
            {
                Name = "Corfedo", Title = "Corfedo", Version = "1.0.0", WebsiteUrl = "https://docs.corfedo.ai",
                Description = "Search, read and understand code across your repositories.",
                Icons = [new() { Source = Icon, MimeType = "image/svg+xml", Sizes = ["any"] }]
            };
            // The instructions name the connection's tools, so they are rendered for the requests that return them. Stateless serving
            // creates the options for each request, so setting them affects only this request.
            options.Filters.Message.IncomingFilters.Add(next => async (context, cancellationToken) =>
            {
                if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.Initialize or RequestMethods.ServerDiscover })
                    context.Server.ServerOptions.ServerInstructions = await ServerInstructions.RenderAsync(context.Services, cancellationToken);
                await next(context, cancellationToken);
            });
            // A connection is offered the tools its scopes grant the permissions for, in catalog order, and Corfedo AI's tools after them
            // while they are offered; calling another is denied. The catalog tools stay listed while Corfedo AI's status cannot be read.
            options.Filters.Request.ListToolsFilters.Add(next => async (context, cancellationToken) =>
            {
                var result = await next(context, cancellationToken);
                var permitted = ToolCatalog.Permitted(CatalogTool.Delegated(context.Services)).Select(x => x.Name).ToList();
                try { if (await AskTools.OfferedAsync(context.Services, cancellationToken)) permitted.AddRange(AskTools.Names); }
                catch (OperationFailure failure) when (failure.Code is FailureCode.Unavailable or FailureCode.DeadlineExceeded) { }
                result.Tools = [.. result.Tools.Where(x => permitted.Contains(x.Name)).OrderBy(x => permitted.IndexOf(x.Name))];
                return result;
            });
            options.Filters.Request.CallToolFilters.Add(next => async (context, cancellationToken) =>
            {
                // Unknown tools and protocol violations remain SDK JSON-RPC errors.
                if (context.MatchedPrimitive is not McpServerTool tool) return await next(context, cancellationToken);
                try
                {
                    if (!await PermitsAsync(context.Services, tool.ProtocolTool.Name, cancellationToken)) return McpErrors.Failure(FailureCode.PermissionDenied, context);
                    return await next(context, cancellationToken);
                }
                catch (OperationFailure failure) { return McpErrors.Failure(failure, context); }
                catch (JsonException) { return McpErrors.Failure(FailureCode.InvalidArgument, context); }
                catch (ArgumentException) { return McpErrors.Failure(FailureCode.InvalidArgument, context); }
                catch (McpProtocolException) { throw; }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception) { return McpErrors.Failure(FailureCode.Internal, context); }
            });
        }).WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools([.. ToolCatalog.Tools.Select(McpServerTool (definition) => new CatalogTool(definition)), new AskTool(), new AskOutputTool(), new AskCancelTool()])
            .WithResources([new ConversationFileResource()]);
        return services;
    }

    // Whether the connection may call the tool; only Corfedo AI's tools read Corfedo AI's status.
    private static async Task<bool> PermitsAsync(IServiceProvider? services, string name, CancellationToken cancellationToken) =>
        AskTools.Names.Contains(name) ? await AskTools.OfferedAsync(services, cancellationToken)
            : ToolCatalog.Permitted(CatalogTool.Delegated(services)).Any(x => x.Name == name);

    /// <summary>
    /// Maps the MCP endpoints, admitted for the Mcp channel; a failed admission challenges with the resource metadata and default scopes.
    /// Stateless sessions offer no server-sent stream and keep no session to delete, so GET and DELETE answer 405 with <c>Allow: POST</c>,
    /// which clients read as "no stream". Mapping them keeps another route, such as the Web client's fallback, from answering 404, which
    /// clients read as an expired session.
    /// </summary>
    internal static IEndpointConventionBuilder MapCorfedoMcp(this IEndpointRouteBuilder app)
    {
        app.MapMethods(Path, [HttpMethods.Get, HttpMethods.Delete], (HttpContext context) =>
        {
            context.Response.Headers.Allow = HttpMethods.Post;
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        }).WithName("mcpMethodNotAllowed");
        return app.MapMcp(Path).WithMetadata(new ChannelAdmission
        {
            Channel = InvocationChannel.Mcp, ChallengeScheme = McpAuthenticationDefaults.AuthenticationScheme, ChallengeScopes = Scopes
        });
    }
}
