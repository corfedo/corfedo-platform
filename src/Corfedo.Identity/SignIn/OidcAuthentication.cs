using System.Security.Claims;
using System.Text.Json;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Contracts.Execution;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Corfedo.Runtime.Hosting;
using Corfedo.Identity.Sessions;
using Corfedo.Runtime.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Identity.SignIn;

public static class OidcAuthentication
{
    /// <summary>Marks the protected state of a test sign-in; the callback selects the test scheme by it.</summary>
    internal const string TestStatePrefix = "test.";
    /// <summary>Marks the protected state of a recovery verification sign-in; the callback selects the verification scheme by it.</summary>
    internal const string VerifyStatePrefix = "verify.";
    private const string LinkSessionProperty = "corfedo:link-session";
    private const string AcrProperty = "corfedo:required-acr";
    private const string AmrProperty = "corfedo:required-amr";
    private const string MaxAgeProperty = "corfedo:max-age-seconds";
    private static readonly object GroupsItem = new();

    /// <summary>
    /// The browser cookie and OIDC sign-in through the stored connections. Connection schemes resolve on demand from the connection trust
    /// snapshot (<see cref="SignInSchemeSource"/>) and are never request handlers; <see cref="MapSignInCallbacks"/> routes each connection's
    /// callback to its handler. The process registers the authentication services, the issuer egress setting, the authentication database and
    /// the connection trust snapshot store.
    /// </summary>
    internal static IServiceCollection AddCorfedoOidc(this IServiceCollection services)
    {
        new AuthenticationBuilder(services).AddCookie(AuthenticationIdentity.BrowserScheme, options =>
        {
            options.CookieManager = new BrowserCookieManager();
            options.Cookie.Name = "__Host-corfedo";
            options.Cookie.Path = "/";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.SlidingExpiration = false;
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = 401;
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = context =>
            {
                context.Response.StatusCode = 403;
                return Task.CompletedTask;
            };
        });
        services.AddOptions<CookieAuthenticationOptions>(AuthenticationIdentity.BrowserScheme)
            .Configure<ITicketStore>((options, store) => options.SessionStore = store);
        services.AddSingleton(provider => new IssuerHttp(provider.GetRequiredService<IssuerEgress>()));
        services.AddSingleton(provider => new SignInConnectionTrustSource(provider.GetRequiredService<AuthenticationDatabase>().Options,
            provider.GetRequiredService<SecretEncryption>()));
        services.AddSingleton<SignInSchemeRegistry>();
        services.AddSingleton<IAuthenticationSchemeSource, SignInSchemeSource>();
        services.AddSingleton<IConfigureOptions<OpenIdConnectOptions>, SignInSchemeOptions>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<OpenIdConnectOptions>, OpenIdConnectPostConfigureOptions>());
        return services;
    }

    /// <summary>
    /// Routes <c>/oauth/callback/{connection}</c> to the connection's working scheme, or to its test or verification scheme when the returned state
    /// carries that scheme's marker. A modified marker selects a scheme that cannot unprotect the state, so the callback fails. Only the issuer
    /// maps the callbacks: it completes every sign-in, including those Web starts at the same origin.
    /// </summary>
    internal static IEndpointConventionBuilder MapSignInCallbacks(this IEndpointRouteBuilder app) =>
        app.MapMethods(IssuerPaths.CallbackPrefix + "/{connection:guid}", [HttpMethods.Get, HttpMethods.Post],
            async (Guid connection, HttpContext context) =>
        {
            var state = context.Request.HasFormContentType ? (await context.Request.ReadFormAsync(context.RequestAborted))["state"].ToString()
                : context.Request.Query["state"].ToString();
            var scheme = state.StartsWith(TestStatePrefix, StringComparison.Ordinal) ? SignInSchemes.Test(connection)
                : state.StartsWith(VerifyStatePrefix, StringComparison.Ordinal) ? SignInSchemes.Verify(connection) : SignInSchemes.Working(connection);
            var handlers = context.RequestServices.GetRequiredService<IAuthenticationHandlerProvider>();
            if (await handlers.GetHandlerAsync(context, scheme) is IAuthenticationRequestHandler handler && await handler.HandleRequestAsync()) return;

            await FailureAsync(context, SignInFailure.Failed);
        }).AllowAnonymous().ExcludeFromDescription();

    /// <summary>
    /// A sign-in that <paramref name="flow"/>, Web or the issuer's authorization page, starts and that returns to <paramref name="returnPath"/>.
    /// </summary>
    public static AuthenticationProperties ChallengeProperties(string returnPath, InvocationChannel flow, SessionReference? link = null)
    {
        BrowserReturnPath.Validate(returnPath);
        var properties = new AuthenticationProperties { RedirectUri = returnPath };
        properties.Items[SignInSchemes.FlowProperty] = SignInSchemes.Flow(flow);
        if (link is not null)
        {
            if (!SessionAdmission.Valid(link)) throw new ArgumentException("Linking requires a bound current session.");
            properties.Items[LinkSessionProperty] = JsonSerializer.Serialize(link);
        }

        return properties;
    }

    /// <summary>
    /// Requests upstream authentication no older than <paramref name="maxAgeSeconds"/>; completion fails unless the validated ID token
    /// supplies a sufficiently recent auth_time.
    /// </summary>
    public static AuthenticationProperties FreshAuthenticationProperties(string returnPath, InvocationChannel flow, int maxAgeSeconds,
        SessionReference? link = null, string? acr = null, string? amr = null)
    {
        if (maxAgeSeconds < 0) throw new ArgumentOutOfRangeException(nameof(maxAgeSeconds));
        var properties = ChallengeProperties(returnPath, flow, link);
        if (acr is not null) properties.Items[AcrProperty] = acr;
        if (amr is not null) properties.Items[AmrProperty] = amr;
        properties.Items[MaxAgeProperty] = maxAgeSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return properties;
    }

    internal static string? StatePrefix(SignInSchemeKind kind) => kind switch
    {
        SignInSchemeKind.Test => TestStatePrefix,
        SignInSchemeKind.Verify => VerifyStatePrefix,
        _ => null,
    };

    internal static void Configure(OpenIdConnectOptions options, OidcTrustConfiguration connection, Guid owner, SignInSchemeKind kind, IssuerHttp http)
    {
        var test = kind != SignInSchemeKind.Working;
        options.Authority = connection.Issuer;
        options.ClientId = connection.ClientId;
        options.ClientSecret = connection.ClientSecret;
        options.SignInScheme = AuthenticationIdentity.BrowserScheme;
        options.CallbackPath = SignInSchemes.CallbackPath(connection.ConnectionId);
        options.Backchannel = http.Client;
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.UsePkce = true;
        options.RequireHttpsMetadata = true;
        options.MapInboundClaims = false;
        options.SaveTokens = false;
        options.GetClaimsFromUserInfoEndpoint = false;
        options.UseTokenLifetime = false;

        // The framework strips acr from the principal by default; it is verified authentication evidence we record.
        options.ClaimActions.Remove("acr");
        options.Scope.Clear();
        foreach (var scope in connection.Scopes) options.Scope.Add(scope);

        options.TokenValidationParameters.ValidateAudience = true;
        options.TokenValidationParameters.ValidAudience = connection.ClientId;
        options.TokenValidationParameters.ValidateIssuer = true;
        options.TokenValidationParameters.IssuerValidator = (issuer, _, _) => string.Equals(issuer, connection.Issuer, StringComparison.Ordinal)
            ? issuer : throw new SecurityTokenInvalidIssuerException("OIDC issuer does not match stored trust.");
        options.TokenValidationParameters.ValidateLifetime = true;
        options.TokenValidationParameters.RequireExpirationTime = true;
        options.TokenValidationParameters.RequireSignedTokens = true;
        options.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(30);
        options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.EcdsaSha256];

        options.Events.OnRedirectToIdentityProvider = async context =>
        {
            if (context.Properties.Items.TryGetValue(MaxAgeProperty, out var maxAge) && int.TryParse(maxAge, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds))
            {
                context.ProtocolMessage.MaxAge = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            if (context.Properties.Items.TryGetValue(AcrProperty, out var acr)) context.ProtocolMessage.AcrValues = acr;
            if (context.Properties.Items.TryGetValue(AmrProperty, out var amr))
            {
                context.ProtocolMessage.SetParameter("claims",
                    JsonSerializer.Serialize(new { id_token = new { amr = new { essential = true, values = new[] { amr } } } }));
            }

            var metadata = await context.Options.ConfigurationManager!.GetConfigurationAsync(context.HttpContext.RequestAborted);
            if (!context.Request.IsHttps || !string.Equals(metadata.Issuer, connection.Issuer, StringComparison.Ordinal)
                || Workspace(context.HttpContext) is not { } tenant || tenant != owner
                || (test && !TestedRevision(context.Properties, connection.Revision))
                || (kind != SignInSchemeKind.Test && !await context.HttpContext.RequestServices.GetRequiredService<AuthenticationSessions>()
                    .IsConnectionCurrentAsync(connection.ConnectionId, connection.Revision, connection.Issuer, tenant, context.HttpContext.RequestAborted)))
            {
                context.HandleResponse();
                await FailureAsync(context.HttpContext, SignInFailure.Unavailable, context.Properties.RedirectUri);
            }
        };
        options.Events.OnTokenValidated = async context =>
        {
            var metadata = await context.Options.ConfigurationManager!.GetConfigurationAsync(context.HttpContext.RequestAborted);
            if (!string.Equals(metadata.Issuer, connection.Issuer, StringComparison.Ordinal))
            {
                context.Fail("Discovery issuer does not match stored trust.");
            }
            // The groups claim is read from the validated token's payload: the principal has no claim for an empty list.
            else if (connection.GroupsClaim is not null && context.TokenEndpointResponse?.IdToken is { } token)
            {
                context.HttpContext.Items[GroupsItem] = connection.GroupClaim(new JsonWebToken(token));
            }
        };
        options.Events.OnTicketReceived = async context =>
        {
            if (!context.Request.IsHttps || Workspace(context.HttpContext) is not { } tenant || tenant != owner)
            {
                context.HandleResponse();
                await FailureAsync(context.HttpContext, SignInFailure.Failed);
                return;
            }

            var properties = context.Properties ?? throw new InvalidOperationException("OIDC state is missing.");
            var principal = context.Principal ?? throw new InvalidOperationException("OIDC principal is missing.");
            // The flow that started the sign-in is the origin of everything its completion invokes; there is no default.
            if (connection.Subject(principal) is not { } subject
                || SignInSchemes.ParseFlow(properties.Items.TryGetValue(SignInSchemes.FlowProperty, out var stamped) ? stamped : null) is not { } flow)
            {
                context.HandleResponse();
                await FailureAsync(context.HttpContext, SignInFailure.Failed, context.ReturnUri);
                return;
            }

            // A request for fresh authentication is satisfied only by a validated auth_time within max_age, allowing 30 seconds of
            // clock skew either way.
            if (properties.Items.TryGetValue(MaxAgeProperty, out var requiredAge)
                && (!int.TryParse(requiredAge, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                        out var allowedSeconds)
                    || AuthTime(principal) is not { } authenticatedAt
                    || authenticatedAt > DateTimeOffset.UtcNow.AddSeconds(30)
                    || DateTimeOffset.UtcNow - authenticatedAt > TimeSpan.FromSeconds(allowedSeconds + 30)))
            {
                context.HandleResponse();
                await FailureAsync(context.HttpContext, SignInFailure.Failed, context.ReturnUri);
                return;
            }

            if ((properties.Items.TryGetValue(AcrProperty, out var requiredAcr) && principal.FindFirst("acr")?.Value != requiredAcr)
                || (properties.Items.TryGetValue(AmrProperty, out var requiredAmr) && !principal.FindAll("amr").Any(x => x.Value == requiredAmr)))
            {
                context.HandleResponse();
                await FailureAsync(context.HttpContext, SignInFailure.Failed, context.ReturnUri);
                return;
            }

            if (test)
            {
                context.HandleResponse();
                await RecordTestAsync(context.HttpContext, properties, context.ReturnUri, connection, tenant, subject, principal, flow,
                    kind == SignInSchemeKind.Verify);
                return;
            }

            // A groups claim that cannot be read fails the sign-in; stale memberships are never kept as current.
            var groups = Groups(context.HttpContext, connection);
            if (groups is { Error: not null })
            {
                context.HandleResponse();
                await FailureAsync(context.HttpContext, SignInFailure.Groups, context.ReturnUri);
                return;
            }

            var link = properties.Items.TryGetValue(LinkSessionProperty, out var encoded) && encoded is not null
                ? JsonSerializer.Deserialize<SessionReference>(encoded) : null;
            CurrentSession result;
            var origin = context.HttpContext.RequestOrigin();
            try
            {
                result = await context.HttpContext.RequestServices.GetRequiredService<AuthenticationSessions>().CompleteAsync(new()
                {
                    ConnectionId = connection.ConnectionId,
                    ConnectionRevision = connection.Revision,
                    TenantId = tenant,
                    Issuer = connection.Issuer,
                    Subject = subject,
                    // Display names are kept up to 200 characters and email addresses up to 320, the longest valid address.
                    DisplayName = Profile(principal, connection.DisplayNameClaim, 200),
                    Email = Profile(principal, connection.EmailClaim, 320),
                    AuthenticatedAt = AuthTime(principal),
                    AuthenticationContextClass = principal.FindFirst("acr")?.Value,
                    AuthenticationMethods = principal.FindAll("amr").Select(x => x.Value).Distinct(StringComparer.Ordinal).Take(17).ToArray(),
                    AdmissionClaims = connection.AdmissionClaims(principal),
                    GroupClaimValues = groups?.Values,
                }, origin, link, context.HttpContext.RequestAborted);
                // Workspace admission is a Gateway operation the issuer invokes with the new session.
                await context.HttpContext.RequestServices.GetRequiredService<IWorkspaceAdmission>()
                    .AdmitAsync(result.Reference, tenant, origin, flow, context.HttpContext.RequestAborted);
            }
            catch (OperationFailure failure)
            {
                context.HandleResponse();
                await FailureAsync(context.HttpContext, SignInFailure.For(failure.Code), context.ReturnUri);
                return;
            }

            BrowserCookieManager.BeginSession(context.HttpContext);
            context.Principal = AuthenticationIdentity.Principal(result.Reference, AuthenticationIdentity.BrowserScheme);
            properties.Items.Remove(LinkSessionProperty);
            properties.ExpiresUtc = result.ExpiresAt;
            properties.AllowRefresh = false;
            properties.IsPersistent = false;
        };

        // An error the provider returned (the person cancelled or is not assigned) is told apart from a failed protocol exchange.
        options.Events.OnRemoteFailure = context =>
        {
            context.HandleResponse();
            var request = context.HttpContext.Request;
            var refused = (request.HasFormContentType ? request.Form["error"] : request.Query["error"]).Count > 0;
            return FailureAsync(context.HttpContext, refused ? SignInFailure.Refused : SignInFailure.Failed, context.Properties?.RedirectUri);
        };
    }

    // A test or verification sign-in records its result for the browser or setup session that started it and returns to the page that started
    // it; it creates no session. A setup session verifies through the working revision, and so does a browser session proving a SCIM directory.
    private static async Task RecordTestAsync(HttpContext context, AuthenticationProperties properties, string? returnPath,
        OidcTrustConfiguration connection, Guid tenant, string subject, ClaimsPrincipal principal, InvocationChannel flow, bool verification)
    {
        var tester = properties.Items.TryGetValue(SignInSchemes.TesterProperty, out var encoded) && encoded is not null
            ? JsonSerializer.Deserialize<SessionReference>(encoded) : null;
        Guid? setup = properties.Items.TryGetValue(SignInSchemes.SetupProperty, out var started) && Guid.TryParseExact(started, "N", out var session)
            ? session : null;
        Guid? proof = properties.Items.TryGetValue(SignInSchemes.ProofProperty, out var proven) && Guid.TryParseExact(proven, "N", out var directory)
            ? directory : null;
        if ((tester is null) == (setup is null)
            || (verification && setup is null && proof is null)
            || (proof is not null && (!verification || tester is null))
            || !TestedRevision(properties, connection.Revision) || returnPath is null
            || context.RequestServices.GetService<ISignInTestRecorder>() is not { } recorder)
        {
            await FailureAsync(context, SignInFailure.Failed, returnPath);
            return;
        }

        var groups = Groups(context, connection);
        try
        {
            await context.RequestServices.GetRequiredService<AuthenticationSessions>().RecordProofAsync(connection.Issuer, connection.SubjectMapping, subject,
                context.RequestAborted);
            await recorder.RecordAsync(new()
            {
                ConnectionId = connection.ConnectionId,
                Revision = connection.Revision,
                TenantId = tenant,
                Tester = tester,
                SetupSessionId = setup,
                Verification = verification,
                ScimDirectoryId = proof,
                Subject = subject,
                Email = Profile(principal, connection.EmailClaim, 320),
                DisplayName = Profile(principal, connection.DisplayNameClaim, 200),
                Admitted = connection.Admits(principal),
                GroupValues = groups?.Values,
                GroupsError = groups?.Error,
            }, context.RequestOrigin(), flow, context.RequestAborted);
        }
        catch (OperationFailure failure)
        {
            await FailureAsync(context, SignInFailure.For(failure.Code), returnPath);
            return;
        }

        BrowserReturnPath.Validate(returnPath);
        context.Response.Redirect(returnPath);
    }

    // A connection with a groups claim always has a result: the token was read when it was validated.
    private static SignInGroupClaim? Groups(HttpContext context, OidcTrustConfiguration connection) => connection.GroupsClaim is null ? null
        : context.Items[GroupsItem] as SignInGroupClaim ?? new() { Error = AccessGroupsError.Missing };

    private static bool TestedRevision(AuthenticationProperties properties, long revision) =>
        properties.Items.TryGetValue(SignInSchemes.TestRevisionProperty, out var value)
        && value == revision.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // Sign-in runs on a workspace's canonical host; the session is created for that workspace.
    private static Guid? Workspace(HttpContext context) =>
        context.Features.Get<RequestHost>() is { Kind: RequestHostKind.Workspace, TenantId: { } tenant } ? tenant : null;

    // auth_time is honored only when the validated ID token supplied a well-formed value; 253402300799 is 9999-12-31T23:59:59Z, the
    // largest time DateTimeOffset holds.
    private static DateTimeOffset? AuthTime(ClaimsPrincipal principal) =>
        principal.FindFirst("auth_time") is { Value: var value } && long.TryParse(value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and < 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    // Profile claims are display data; a missing, repeated or oversized value is omitted rather than failing sign-in.
    private static string? Profile(ClaimsPrincipal principal, string? claim, int maximumLength) =>
        claim is not null && principal.FindAll(claim).ToArray() is [{ Value: { Length: > 0 } value }] && value.Length <= maximumLength ? value : null;

    /// <summary>
    /// A failed sign-in on a workspace host returns the browser to the page it started from, or the workspace root, with the reason for
    /// that page to explain. A request without HTTPS or outside a workspace host has no page to return to and is refused.
    /// </summary>
    internal static Task FailureAsync(HttpContext context, string reason, string? returnPath = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.Request.IsHttps && Workspace(context) is not null)
        {
            // 303 turns the provider's form_post callback into a GET of the page.
            context.Response.StatusCode = StatusCodes.Status303SeeOther;
            context.Response.Headers.Location = BrowserReturnPath.WithSignInFailure(returnPath, reason);
            return Task.CompletedTask;
        }

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return context.Response.WriteAsJsonAsync(new { error = "authentication_failed" }, context.RequestAborted);
    }
}
