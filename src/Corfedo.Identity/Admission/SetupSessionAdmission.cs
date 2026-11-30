using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Runtime.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.Admission;

/// <summary>
/// Admits the setup session cookie. Setup operations are invoked as the installation's system actor in the session's workspace, with the
/// session as the credential reference and no workspace permission. An admitted request carries the <see cref="SetupCredential"/> feature.
/// </summary>
internal sealed class SetupSessionAdmission : IChannelAdmission
{
    public Task<InvocationAuthority> AdmitAsync(HttpContext context, InvocationChannel channel) => AdmitAsync(context, channel, channel);

    /// <summary>The setup authority of the request's setup session on <paramref name="channel"/>, with <paramref name="origin"/> as the
    /// flow.</summary>
    public async Task<InvocationAuthority> AdmitAsync(HttpContext context, InvocationChannel channel, InvocationChannel origin)
    {
        var credential = await CredentialAsync(context)
            ?? throw new OperationFailure(FailureCode.Unauthenticated, "The setup session has ended. Start again.");
        context.Features.Set(credential);
        return Authority(context.RequestServices, credential, context.RequestOrigin(), channel, origin);
    }

    /// <summary>The setup authority of <paramref name="credential"/>.</summary>
    public static InvocationAuthority Authority(IServiceProvider services, SetupCredential credential, RequestOrigin request,
        InvocationChannel channel, InvocationChannel origin)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        return new()
        {
            ActorId = credential.SystemActorId, TenantId = credential.WorkspaceId, Permissions = DelegatedPermissions.None,
            Selection = ResourceSelection.All, ContinuityId = credential.SessionId,
            ValidUntil = services.GetRequiredService<InvocationLifetimeOptions>().UnaryDeadline(now, credential.ExpiresAt),
            Provenance = ChannelAdmissions.Provenance(credential.SessionId, request, channel, origin)
        };
    }

    // The cookie is host-only; on a workspace host it is honored only for that workspace's session.
    private static async Task<SetupCredential?> CredentialAsync(HttpContext context)
    {
        if (!context.Request.Cookies.TryGetValue(SetupSessionCookie.Name, out var value) || string.IsNullOrEmpty(value)) return null;
        var credential = await context.RequestServices.GetRequiredService<ISetupSessions>().AuthenticateAsync(value, context.RequestAborted);
        return credential is not null && context.Features.Get<RequestHost>() is { } host
            && (host.Kind is RequestHostKind.Finder or RequestHostKind.Setup || host.Kind == RequestHostKind.Workspace && host.TenantId == credential.WorkspaceId)
            ? credential : null;
    }
}
