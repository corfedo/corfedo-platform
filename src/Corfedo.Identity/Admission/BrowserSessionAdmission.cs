using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Runtime.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.Admission;

/// <summary>
/// Admits the browser session cookie on a workspace host: the session must be current and admitted in the host's workspace. The authority
/// carries every delegated permission; the Gateway evaluates the session's membership on each operation. An admitted request's user is the
/// session's principal.
/// </summary>
internal sealed class BrowserSessionAdmission : IChannelAdmission
{
    public Task<InvocationAuthority> AdmitAsync(HttpContext context, InvocationChannel channel) => AdmitAsync(context, channel, channel);

    /// <summary>The authority of the request's session on <paramref name="channel"/>, with <paramref name="origin"/> as the flow that
    /// started it.</summary>
    public async Task<InvocationAuthority> AdmitAsync(HttpContext context, InvocationChannel channel, InvocationChannel origin)
    {
        var authentication = await context.AuthenticateAsync(AuthenticationIdentity.BrowserScheme);
        if (!authentication.Succeeded || authentication.Principal is not { } principal)
            throw new OperationFailure(FailureCode.Unauthenticated, "A current browser session is required.");
        var session = new SessionReference
        {
            ActorId = AuthenticationIdentity.Identifier(principal, AuthenticationIdentity.ActorClaim),
            SessionId = AuthenticationIdentity.Identifier(principal, AuthenticationIdentity.SessionClaim),
            ConnectionId = AuthenticationIdentity.Identifier(principal, AuthenticationIdentity.ConnectionClaim)
        };
        // Host resolution admits browser requests only on a canonical workspace host.
        var tenantId = context.Features.Get<RequestHost>() is { Kind: RequestHostKind.Workspace, TenantId: { } tenant } ? tenant
            : throw new OperationFailure(FailureCode.NotFound, "The workspace is not available.");
        var authority = await AuthorityAsync(context.RequestServices, session, tenantId, context.RequestOrigin(), channel, origin, context.RequestAborted);
        // Antiforgery tokens bind to the admitted session's principal.
        context.User = principal;
        return authority;
    }

    /// <summary>The authority of <paramref name="session"/> admitted in <paramref name="tenantId"/>.</summary>
    public static async Task<InvocationAuthority> AuthorityAsync(IServiceProvider services, SessionReference session, Guid tenantId,
        RequestOrigin request, InvocationChannel channel, InvocationChannel origin, CancellationToken cancellationToken)
    {
        // A session the workspace does not admit returns the browser to its sign-in page.
        var current = await services.GetRequiredService<IAuthenticationSessions>().RequireTenantSessionAsync(session, tenantId, request.NetworkAddress, cancellationToken)
            ?? throw new OperationFailure(FailureCode.Unauthenticated, "A current browser session is required.");
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        return new()
        {
            Selection = ResourceSelection.All, ContinuityId = session.SessionId, Permissions = DelegatedPermissions.ActiveAll,
            ValidUntil = services.GetRequiredService<InvocationLifetimeOptions>().UnaryDeadline(now, current.ExpiresAt), ActorId = session.ActorId,
            TenantId = tenantId, Provenance = ChannelAdmissions.Provenance(session.SessionId, request, channel, origin)
        };
    }
}
