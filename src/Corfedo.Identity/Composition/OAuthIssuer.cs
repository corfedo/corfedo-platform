using Corfedo.Identity.NetworkPolicies;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Identity.OAuth;
using Corfedo.Identity.OAuth.ClientMetadata;
using Corfedo.Identity.OAuth.Issuer;
using Corfedo.Identity.OAuth.Issuer.Interaction;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.EntityFrameworkCore.Models;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;
using static OpenIddict.Server.OpenIddictServerHandlers;

namespace Corfedo.Identity.Composition;

/// <summary>
/// The OAuth issuer server and its interaction pages, over the browser session: protocol endpoints, credential lifecycle hooks, client
/// metadata resolution (<c>Identity:OAuth:ClientMetadata</c>), bounded maintenance (<c>Identity:OAuth:Maintenance</c>) and the issuer's key set
/// (<c>Identity:OAuth:KeySetFile</c>, loaded by <see cref="OAuthKeyMaterial"/>). Its protocol endpoints and discovery documents require HTTPS and
/// run as identity operations, after host resolution and before authentication.
/// </summary>
public sealed class OAuthIssuer : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<OAuthKeyMaterial>().Requires<OAuthStores>().Requires<IdentitySettings>().Requires<PublicIngress>()
            .Requires<RequestAuthentication>().Requires<BrowserSignIn>();
        component.Settings<OAuthMaintenanceOptions>();
        component.Settings<ClientMetadataOptions>();
        component.ReadsConfiguration("Identity:OAuth:KeySetFile");
        component.Services(services =>
        {
            services.AddSingleton<IValidateOptions<OAuthMaintenanceOptions>, MaintenanceRetention>()
                .AddSingleton<IValidateOptions<ClientMetadataOptions>, ClientMetadataEnvironment>();
            services.AddRazorPages().AddApplicationPart(typeof(OAuthIssuer).Assembly);
            services.AddSingleton<IConfigureOptions<OpenIddictServerOptions>, OAuthServerKeys>();
            services.TryAddSingleton<NetworkAccessDenials>();
            services.AddScoped<OAuthMaintenance>().AddScoped<ClientRegistry>()
                .AddHostedService<OAuthMaintenanceService>().AddScoped<OAuthRequestTransaction>().AddScoped<OAuthPipeline>()
                .AddScoped<DpopTokenEndpoint>().AddScoped<IssueClientTokens>().AddScoped<AuthorizationInteraction>()
                .AddScoped<Corfedo.Identity.OAuth.Issuer.Interaction.BrowserSignIn>().AddScoped<ClientMetadataResolution>()
                .AddScoped<ClientMetadataResolution.CachedRequest>()
                .AddSingleton<NewClientLimits>().AddSingleton<ClientMetadataMetrics>().AddSingleton(p => new ClientMetadataFetcher(p.GetRequiredService<ClientMetadataOptions>()));
            // The issuer's managers note framework revocations and failed framework writes on the request transaction (OAuthPipeline).
            services.AddOpenIddict().AddCore(core => core
                .ReplaceAuthorizationManager<OpenIddictEntityFrameworkCoreAuthorization<Guid>, IssuerAuthorizationManager>()
                .ReplaceTokenManager<OpenIddictEntityFrameworkCoreToken<Guid>, IssuerTokenManager>()).AddServer(server =>
            {
                // No static issuer: each workspace host is its own issuer (WorkspaceIssuer).
                // OpenIddict takes endpoint paths relative to the issuer, without the leading slash.
                server.SetAuthorizationEndpointUris(IssuerPaths.Authorize[1..]).SetTokenEndpointUris(IssuerPaths.Token[1..])
                    .SetJsonWebKeySetEndpointUris(IssuerPaths.KeySet[1..]);
                server.AllowAuthorizationCodeFlow().AllowRefreshTokenFlow().AllowClientCredentialsFlow();
                server.RequireProofKeyForCodeExchange();
                server.Configure(settings => settings.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain));
                server.RegisterScopes([.. Corfedo.Contracts.Identity.ClientScopes.All]);
                // The issuer issues no identity tokens, so discovery does not advertise openid.
                server.Configure(settings => settings.Scopes.Remove(Scopes.OpenId));
                // Public clients (none) and key-based clients (private_key_jwt); no shared secrets.
                server.Configure(settings =>
                {
                    settings.ClientAuthenticationMethods.Clear();
                    settings.ClientAuthenticationMethods.UnionWith([ClientAuthenticationMethods.None, ClientAuthenticationMethods.PrivateKeyJwt]);
                });
                // Resources are per host and clients serve every workspace, so neither a static resource list nor
                // per-client resource permissions apply; WorkspaceIssuer requires the host's own resource instead.
                server.DisableResourceValidation().IgnoreResourcePermissions();
                WorkspaceIssuer.Register(server);
                // Keys and lifetimes come from OAuthServerKeys.
                server.DisableAccessTokenEncryption();
                server.SetRefreshTokenReuseLeeway(null);
                // Every authorization request is stored as a request token and the browser is redirected to the endpoint with only client_id
                // and request_uri, so the page, its form and the upstream sign-in carry a short address for any request size.
                server.EnableAuthorizationRequestCaching();
                server.UseAspNetCore().EnableAuthorizationEndpointPassthrough();

                // Client assertions use ES256, decided before cryptographic validation.
                server.AddEventHandler<ValidateTokenContext>(builder => builder.UseInlineHandler(context =>
                {
                    if (context.ValidTokenTypes.Contains(TokenTypeIdentifiers.Private.ClientAssertion))
                        context.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256];
                    return ValueTask.CompletedTask;
                }).SetOrder(Protection.ResolveTokenValidationParameters.Descriptor.Order + 100));
                server.AddEventHandler<ValidateTokenContext>(builder => builder.UseInlineHandler(context =>
                {
                    if (context.Principal is { } principal)
                    {
                        if (!DpopBinding.TryRead(principal, out var jkt)) context.Reject(Errors.InvalidToken);
                        else if (jkt is not null) context.DisableProofOfPossessionValidation = true;
                    }
                    return ValueTask.CompletedTask;
                }).SetOrder(Protection.ValidateProofOfPossession.Descriptor.Order - 500));
                server.AddEventHandler<ValidateTokenContext>(builder => builder.UseScopedHandler<OAuthPipeline>()
                    .SetOrder(Protection.RestoreTokenEntryProperties.Descriptor.Order - 500));
                server.AddEventHandler<ProcessAuthenticationContext>(builder => builder.UseScopedHandler<OAuthPipeline>().SetOrder(int.MaxValue - 100_000));
                server.AddEventHandler<ProcessAuthenticationContext>(builder => builder.UseScopedHandler<DpopTokenEndpoint>()
                    .SetOrder(ReformatValidatedTokens.Descriptor.Order + 1_000));
                server.AddEventHandler<HandleConfigurationRequestContext>(builder => builder.UseScopedHandler<DpopTokenEndpoint>()
                    .SetOrder(Discovery.AttachAdditionalMetadata.Descriptor.Order - 500));
                // Before client validation for a new authorization request; after the cached parameters are restored for a request_uri.
                server.AddEventHandler<ProcessAuthenticationContext>(builder => builder.UseScopedHandler<ClientMetadataResolution>()
                    .SetOrder(ValidateClientAssertion.Descriptor.Order - 500));
                server.AddEventHandler<ProcessAuthenticationContext>(builder => builder.UseScopedHandler<ClientMetadataResolution.CachedRequest>()
                    .SetOrder(RestoreParametersFromRequestToken.Descriptor.Order + 500));
                server.AddEventHandler<HandleConfigurationRequestContext>(builder => builder.UseScopedHandler<ClientMetadataResolution>()
                    .SetOrder(Discovery.AttachAdditionalMetadata.Descriptor.Order - 400));
                server.AddEventHandler<HandleTokenRequestContext>(builder => builder.UseScopedHandler<IssueClientTokens>());
                server.AddEventHandler<ProcessSignInContext>(builder => builder.UseInlineHandler(context =>
                {
                    if (context.AccessTokenPrincipal is { } token && context.Principal is { } principal
                        && DpopBinding.TryRead(principal, out var jkt) && jkt is not null)
                        DpopBinding.Set(token, jkt);
                    return ValueTask.CompletedTask;
                }).SetOrder(PrepareAccessTokenPrincipal.Descriptor.Order + 500));
                server.AddEventHandler<ProcessSignInContext>(builder => builder.UseInlineHandler(context =>
                {
                    if (context.AccessTokenPrincipal is { } token && DpopBinding.TryRead(token, out var jkt) && jkt is not null)
                        context.Response.TokenType = "DPoP";
                    return ValueTask.CompletedTask;
                }).SetOrder(AttachSignInParameters.Descriptor.Order + 500));
                // Commit before the ASP.NET Core adapter attaches the status code and writes the protocol response.
                server.AddEventHandler<ApplyTokenResponseContext>(builder => builder.UseScopedHandler<OAuthPipeline>()
                    .SetOrder(OpenIddictServerAspNetCoreHandlers.AttachHttpResponseCode<ApplyTokenResponseContext>.Descriptor.Order - 1_000));
                server.AddEventHandler<ApplyAuthorizationResponseContext>(builder => builder.UseScopedHandler<OAuthPipeline>()
                    .SetOrder(OpenIddictServerAspNetCoreHandlers.AttachHttpResponseCode<ApplyAuthorizationResponseContext>.Descriptor.Order - 1_000));
            });
            // The ASP.NET Core integration adds client_secret_basic while configuring the server options; no client uses a shared secret.
            services.PostConfigure<OpenIddictServerOptions>(settings => settings.ClientAuthenticationMethods.Remove(ClientAuthenticationMethods.ClientSecretBasic));
        });
        component.Use(Stages.OAuth, application => application.UseCorfedoOAuthIssuerIngress(IngressFailureFormats.For(application.ApplicationServices)));
        component.Endpoints(endpoints => endpoints.MapCorfedoOAuthPages());
    }

    /// <summary>The maintenance retention basis covers every refresh lifetime the issuer can produce.</summary>
    private sealed class MaintenanceRetention(IOptions<OAuthSettings> settings) : IValidateOptions<OAuthMaintenanceOptions>
    {
        public ValidateOptionsResult Validate(string? name, OAuthMaintenanceOptions options)
        {
            try
            {
                options.ValidateRetention(settings.Value);
                return ValidateOptionsResult.Success;
            }
            catch (InvalidOperationException exception)
            {
                return ValidateOptionsResult.Fail(exception.Message);
            }
        }
    }

    /// <summary>Development-only client metadata options are rejected outside the development environment.</summary>
    private sealed class ClientMetadataEnvironment(IHostEnvironment environment) : IValidateOptions<ClientMetadataOptions>
    {
        public ValidateOptionsResult Validate(string? name, ClientMetadataOptions options)
        {
            try
            {
                options.ValidateEnvironment(environment.IsDevelopment());
                return ValidateOptionsResult.Success;
            }
            catch (InvalidOperationException exception)
            {
                return ValidateOptionsResult.Fail(exception.Message);
            }
        }
    }
}
