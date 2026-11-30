using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Identity.Admission;
using Corfedo.Identity.NetworkPolicies;
using Corfedo.Identity.OAuth;
using Corfedo.Identity.OAuth.Issuer;
using Corfedo.Identity.OAuth.Validation;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Runtime.Snapshots.Composition;
using Corfedo.Troupe;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using OpenIddict.Validation;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Corfedo.Identity.Composition;

/// <summary>
/// Verification-only bearer token validation for the served channels: the issuer's public keys (<see cref="OAuthKeyMaterial"/>), the default
/// authentication scheme, the in-memory client connection state that the change feed keeps current, and client credential admission. Each
/// served channel adds its <see cref="OAuthResourceChannel"/> (<see cref="ApiTokenValidation"/>, <see cref="McpTokenValidation"/>).
/// </summary>
public sealed class TokenValidation : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<OAuthKeyMaterial>().Requires<IdentitySettings>().Requires<PublicIngress>().Requires<RequestAuthentication>()
            .Requires<ChannelAdmissionStage>().Requires<OperationInvocation>();
        component.MultipleAllowed<OAuthResourceChannel>();
        component.Services(services =>
        {
            services.AddSingleton<IConfigureOptions<OpenIddictValidationOptions>, OAuthValidationKeys>();
            services.AddOpenIddict().AddValidation(validation =>
            {
                validation.AddEventHandler<OpenIddict.Validation.OpenIddictValidationEvents.ProcessAuthenticationContext>(handler => handler.UseInlineHandler(context =>
                {
                    var request = context.Transaction.GetHttpRequest();
                    if (request is null) return ValueTask.CompletedTask;
                    var credential = DpopAdmission.Extract(request);
                    request.HttpContext.Features.Set(credential);
                    if (credential.Scheme == "DPoP") context.AccessToken = credential.AccessToken;
                    return ValueTask.CompletedTask;
                }).SetOrder(OpenIddictValidationAspNetCoreHandlers.ExtractAccessTokenFromAuthorizationHeader.Descriptor.Order + 100));
                validation.AddEventHandler<OpenIddict.Validation.OpenIddictValidationEvents.ValidateTokenContext>(handler => handler.UseInlineHandler(context =>
                {
                    if (context.Principal is { } principal)
                    {
                        if (!DpopBinding.TryRead(principal, out var jkt)) context.Reject(Errors.InvalidToken);
                        else if (jkt is not null) context.DisableProofOfPossessionValidation = true;
                    }

                    return ValueTask.CompletedTask;
                }).SetOrder(OpenIddict.Validation.OpenIddictValidationHandlers.Protection.ValidateProofOfPossession.Descriptor.Order - 500));
                // Tokens are valid only for the request's workspace: issued by one of its hosts, for exactly the receiving channel's
                // resource on one of its hosts. A combined process validates only the channel receiving this HTTP request.
                validation.AddEventHandler<OpenIddict.Validation.OpenIddictValidationEvents.ValidateTokenContext>(handler => handler.UseInlineHandler(context =>
                {
                    var origins = WorkspaceOrigins(context.Transaction.GetHttpRequest(), out _);
                    if (origins is null) context.Reject(Errors.InvalidToken);
                    else context.TokenValidationParameters.ValidIssuers = origins.Issuers;
                    return ValueTask.CompletedTask;
                }).SetOrder(OpenIddict.Validation.OpenIddictValidationHandlers.Protection.ResolveTokenValidationParameters.Descriptor.Order + 50));
                validation.AddEventHandler<OpenIddict.Validation.OpenIddictValidationEvents.ValidateTokenContext>(handler => handler.UseInlineHandler(context =>
                {
                    var origins = WorkspaceOrigins(context.Transaction.GetHttpRequest(), out var channel);
                    if (origins is null || context.Principal?.GetAudiences().Length != 1) context.Reject(Errors.InvalidToken);
                    context.ValidAudiences.Clear();
                    if (origins is not null)
                        foreach (var resource in origins.Resources(channel)) context.ValidAudiences.Add(resource);
                    return ValueTask.CompletedTask;
                }).SetOrder(OpenIddict.Validation.OpenIddictValidationHandlers.Protection.ValidateAudiences.Descriptor.Order - 500));
                validation.UseAspNetCore();
            });
            services.AddSingleton<ClientCredentialAdmission>().AddSingleton<DpopAdmission>();
            services.TryAddSingleton<NetworkAccessDenials>();
            services.Configure<AuthenticationOptions>(options => options.DefaultScheme = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        });
        SnapshotStores.Add<Guid, StoredClientConnection, ClientConnectionSource>(component);
        SnapshotStores.Add<Guid, TenantNetworkAccess, TenantNetworkPolicySource>(component);
    }

    /// <summary>Validates bearer tokens for <paramref name="channel"/> and admits its default credential through client credential
    /// admission.</summary>
    internal static void Serve(IServiceCollection services, InvocationChannel channel) => services
        .AddSingleton(new OAuthResourceChannel { Channel = channel })
        .AddKeyedSingleton<IChannelAdmission>(ChannelAdmissions.Key(channel, ChannelCredential.Default),
            (provider, _) => provider.GetRequiredService<ClientCredentialAdmission>());

    // The origins of the request's workspace when the request addresses a served channel; null otherwise.
    private static WorkspaceOriginSet? WorkspaceOrigins(HttpRequest? request, out InvocationChannel channel)
    {
        channel = request is null ? default : ResourceChannel(request);
        var current = channel;
        return channel != default && request!.HttpContext.RequestServices.GetServices<OAuthResourceChannel>().Any(x => x.Channel == current)
            && request.HttpContext.Features.Get<RequestHost>() is { IsWorkspace: true } host
            ? request.HttpContext.RequestServices.GetRequiredService<WorkspaceHosts>().OriginSet(host.Tenant) : null;
    }

    // The channel of the matched endpoint's admission label; a request without an Api or Mcp label addresses no resource.
    private static InvocationChannel ResourceChannel(HttpRequest request) =>
        request.HttpContext.GetEndpoint()?.Metadata.GetMetadata<ChannelAdmission>() is { Channel: InvocationChannel.Api or InvocationChannel.Mcp } label
            ? label.Channel : default;
}

/// <summary>Bearer token validation for the public API (<see cref="InvocationChannel.Api"/>).</summary>
public sealed class ApiTokenValidation : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<TokenValidation>();
        component.Services(services => TokenValidation.Serve(services, InvocationChannel.Api));
    }
}

/// <summary>Bearer token validation for the MCP server (<see cref="InvocationChannel.Mcp"/>).</summary>
public sealed class McpTokenValidation : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<TokenValidation>();
        component.Services(services => TokenValidation.Serve(services, InvocationChannel.Mcp));
    }
}
