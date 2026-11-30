using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Corfedo.Channel.Mcp;

/// <summary>The admitted authority of an MCP request, with the client's self-declared name and version as display provenance.</summary>
internal static class McpInvocation
{
    public static IServiceProvider Services<TParams>(RequestContext<TParams> request) =>
        request.Services ?? throw new InvalidOperationException("MCP request services are required.");

    public static IGateway Gateway(IServiceProvider services) => services.GetRequiredKeyedService<IGateway>(PlatformRole.Mcp);

    public static InvocationAuthority Admitted(IServiceProvider? services) => Http(services).Features.Get<InvocationAuthority>()
        ?? throw new InvalidOperationException("MCP admission is required.");

    /// <summary>The request's unary authority.</summary>
    public static InvocationAuthority Authority<TParams>(RequestContext<TParams> request) => WithClient(Admitted(Services(request)), request);

    /// <summary>The admission of a long-lived wait of the request, valid until the credential expires and at most the maximum stream lifetime.</summary>
    public static ClientStreamAdmission Stream<TParams>(RequestContext<TParams> request)
    {
        var admission = Http(Services(request)).Features.Get<ClientStreamAdmission>() ?? throw new InvalidOperationException("MCP admission is required.");
        return admission with { Authority = WithClient(admission.Authority, request) };
    }

    /// <summary>
    /// A unary authority for an operation after a long wait of the request, once its client connection is checked to be still current; the
    /// request's own unary authority may have expired during the wait.
    /// </summary>
    public static async Task<InvocationAuthority> RenewedAsync<TParams>(RequestContext<TParams> request, CancellationToken cancellationToken)
    {
        var admission = Stream(request);
        if (!await admission.CurrentAsync(cancellationToken))
            throw new OperationFailure(FailureCode.Unauthenticated, "The client connection is no longer current.");
        var services = Services(request);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var renewed = admission.Authority with
        {
            ValidUntil = services.GetRequiredService<InvocationLifetimeOptions>().UnaryDeadline(now, admission.Authority.ValidUntil)
        };
        renewed.Validate();
        return renewed;
    }

    private static HttpContext Http(IServiceProvider? services) =>
        (services ?? throw new InvalidOperationException("MCP request services are required."))
        .GetRequiredService<IHttpContextAccessor>().HttpContext ?? throw new InvalidOperationException("An MCP HTTP request is required.");

    private static InvocationAuthority WithClient<TParams>(InvocationAuthority authority, RequestContext<TParams> request)
    {
        // SDK client information is self-declared display provenance; it never selects authority.
        var client = request.Server.ClientInfo;
        var result = authority with
        {
            Provenance = authority.Provenance with { ClientName = Limit(client?.Name, 128), ClientVersion = Limit(client?.Version, 64) }
        };
        result.Validate();
        return result;
    }

    private static string? Limit(string? value, int maximum) => value?[..Math.Min(value.Length, maximum)];
}
