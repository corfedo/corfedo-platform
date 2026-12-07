using Corfedo.Contracts.Access;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Search;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Corfedo.Channel.Web;

public static partial class WebApiEndpoints
{
    /// <summary>
    /// Registers the Web API. The process registers <see cref="AccessSetupOptions"/> and <see cref="InvocationLifetimeOptions"/> and applies
    /// trusted forwarding and host resolution before it.
    /// </summary>
    internal static IServiceCollection AddWebApi(this IServiceCollection services)
    {
        ServiceCollectionDescriptorExtensions.TryAddSingleton(services, TimeProvider.System);

        // The anonymous sign-in lookup is bounded per client address.
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(SignInLimit, context => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "",
                _ => new() { PermitLimit = 30, Window = TimeSpan.FromMinutes(1) }));

            // Setup secrets, recovery capabilities and hand-off codes are guessed only slowly; each exchange has its own limit per client address.
            // The partition names the matched endpoint, not the request path, which routing matches regardless of case and a trailing slash.
            options.AddPolicy(SetupLimit, context => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                (context.Connection.RemoteIpAddress?.ToString() ?? "") + " "
                    + context.GetEndpoint()?.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName,
                _ => new() { PermitLimit = 5, Window = TimeSpan.FromMinutes(1) }));
        });

        services.AddAntiforgery(options =>
        {
            options.HeaderName = WebApiSecurity.CsrfHeader;
            options.Cookie.Name = WebApiSecurity.CsrfCookie;
            options.Cookie.Path = "/";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
        });

        services.AddOpenApi("web-api", options => options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info.Title = "Corfedo Web API";
            document.Info.Version = "1";
            document.Servers = [];
            return Task.CompletedTask;
        }));
        return services;
    }

    /// <summary>Applies browser transport protections to the Web API routes, after trusted forwarding and host resolution.</summary>
    internal static IApplicationBuilder UseWebApi(this IApplicationBuilder app) => app.UseRateLimiter().Use(async (context, next) =>
    {
        if (!context.Request.Path.StartsWithSegments("/web-api"))
        {
            await next(context);
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (!context.Request.IsHttps)
        {
            await WebApiSecurity.Failure("https_required", "HTTPS is required.", 400).ExecuteAsync(context);
            return;
        }

        // An endpoint whose operation admits larger requests declares its own limit; routing has already selected it.
        if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body)
            body.MaxRequestBodySize = context.GetEndpoint()?.Metadata
                .GetMetadata<Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata>()?.MaxRequestBodySize
                ?? DefaultRequestBytes;

        // Channel admission reads the session from snapshots that fail while the change feed is stale; it leaves the failure body to this stage.
        try
        {
            await next(context);
        }
        catch (OperationFailure error) when (!context.Response.HasStarted)
        {
            await WebApiSecurity.Failure(context, error).ExecuteAsync(context);
            return;
        }

        if (context.Response.HasStarted) return;
        if (context.Features.Get<ChannelAdmissionFailure>() is { } admission)
            await WebApiSecurity.Failure(context, admission.Code, admission.Message).ExecuteAsync(context);
        // Cookie authorization on the session endpoints answers 401 and 403 without a body.
        else if (context.Response.StatusCode is 401 or 403 && context.Response.ContentLength is null)
            await WebApiSecurity.Failure(context.Response.StatusCode == 401 ? FailureCode.Unauthenticated : FailureCode.PermissionDenied,
                SessionRequired).ExecuteAsync(context);
    });

    private const int DefaultRequestBytes = 16 * 1024;

    private const string SessionRequired = "A current authorized browser session is required.";

    internal static void MapWebApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/web-api").WithGroupName("web-api").AddEndpointFilter(WebApiSecurity.Filter);
        group.MapGet("/sign-in", SignIn).WithName("browserSignIn").RequireRateLimiting(SignInLimit)
            .Produces<BrowserSignIn>().Produces<BrowserFailure>(404).Produces(429);
        group.MapGet("/finder", Find).WithName("browserFindWorkspace").RequireRateLimiting(SignInLimit)
            .Produces<BrowserWorkspaceAddress>().Produces<BrowserFailure>(404).Produces(429);
        group.MapGet("/login/{connectionId:guid}", async (Guid connectionId, string? returnUrl, HttpContext context,
            [FromServices] IAuthenticationSessions sessions, CancellationToken cancellationToken) =>
        {
            try
            {
                BrowserReturnPath.Validate(returnUrl ?? "/");
            }
            catch (ArgumentException)
            {
                return WebApiSecurity.Failure(FailureCode.InvalidArgument, "A local return path is required.");
            }

            // A connection the workspace no longer admits returns to the sign-in page, which explains it and offers the current ones.
            var signIn = await sessions.GetSignInAsync(WebApiSecurity.Workspace(context), cancellationToken);
            var admitted = signIn?.Connections ?? [];
            if (!admitted.Any(x => x.ConnectionId == connectionId))
                return Results.Redirect(BrowserReturnPath.WithSignInFailure(returnUrl ?? "/", SignInFailure.Unavailable));
            return Results.Challenge(WebApiSecurity.SignIn(returnUrl ?? "/"), [SignInSchemes.Working(connectionId)]);
        }).WithName("browserLogin").Produces(302).Produces<BrowserFailure>(400);
        MapSetup(group);

        // The session endpoints authorize the cookie alone, without workspace admission: any current cookie session signs out, and the context
        // handler applies its own checks.
        var session = group.MapGroup("")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = AuthenticationIdentity.BrowserScheme });
        var secured = group.MapGroup("").WithMetadata(new ChannelAdmission { Channel = InvocationChannel.Browser });
        foreach (var status in new[] { 400, 401, 403, 404, 409, 503, 504 })
        {
            session.WithMetadata(new ProducesResponseTypeAttribute(typeof(BrowserFailure), status, "application/json"));
            secured.WithMetadata(new ProducesResponseTypeAttribute(typeof(BrowserFailure), status, "application/json"));
        }

        session.MapGet("/session", Session).WithName("browserSession").Produces<BrowserSession>().Produces<BrowserFailure>(401);
        session.MapPost("/logout", Logout).WithName("browserLogout");
        secured.MapPost("/workspace/slug", ChangeTenantSlug).WithName("browserChangeTenantSlug");
        secured.MapPost("/settings/search-diagnostics", ChangeSearchDiagnostics).WithName("browserChangeSearchDiagnostics");
        secured.MapGet("/workspace", Overview).WithName("browserTenant");
        MapMembers(secured);
        secured.MapGet("/directory", Directory).WithName("browserDirectory");
        secured.MapPost("/members/{actorId:guid}", ChangeMember).WithName("browserChangeMember");
        secured.MapPost("/members/{actorId:guid}/remove", RemoveMember).WithName("browserRemoveMember");
        secured.MapPost("/members/{actorId:guid}/allow-rejoin", AllowMemberRejoin).WithName("browserAllowMemberRejoin");
        secured.MapGet("/client-connections", ClientConnections).WithName("browserClientConnections");
        secured.MapGet("/service-accounts", ServiceAccounts).WithName("browserServiceAccounts");
        secured.MapPost("/service-accounts", CreateServiceAccount).WithName("browserCreateServiceAccount");
        secured.MapGet("/service-accounts/{actorId:guid}", ServiceAccount).WithName("browserServiceAccount");
        secured.MapPost("/service-accounts/{actorId:guid}", ChangeServiceAccount).WithName("browserChangeServiceAccount");
        secured.MapPost("/api-keys", CreatePersonalApiKey).WithName("browserCreatePersonalApiKey");
        secured.MapPost("/service-accounts/{actorId:guid}/api-keys", CreateServiceAccountApiKey)
            .WithName("browserCreateServiceAccountApiKey");
        secured.MapPost("/api-keys/{clientConnectionId:guid}/public-keys", ReplaceApiKeyPublicKeys)
            .WithName("browserReplaceApiKeyPublicKeys");
        secured.MapPost("/api-keys/{clientConnectionId:guid}/networks", SetApiKeyNetworks).WithName("browserSetApiKeyNetworks");
        secured.MapGet("/api-keys/repository-choices", ApiKeyRepositoryChoices).WithName("browserApiKeyRepositoryChoices");
        secured.MapPost("/api-keys/repository-check", CheckApiKeyRepositories).WithName("browserCheckApiKeyRepositories");
        secured.MapGet("/api-key-policy", GetApiKeyPolicy).WithName("browserApiKeyPolicy");
        secured.MapPost("/api-key-policy", SetTenantApiKeyPolicy).WithName("browserSetTenantApiKeyPolicy");
        secured.MapPost("/members/{actorId:guid}/api-key-policy", SetMemberApiKeyPolicy).WithName("browserSetMemberApiKeyPolicy");
        secured.MapGet("/api-keys/policy", PersonalApiKeyPolicy).WithName("browserPersonalApiKeyPolicy");
        secured.MapPost("/client-connections/{clientConnectionId:guid}/revoke", RevokeClientConnection)
            .WithName("browserRevokeClientConnection");
        secured.MapGet("/client-access", GetClientAccess).WithName("browserClientAccess");
        secured.MapGet("/client-policy", GetClientPolicy).WithName("browserClientPolicy");
        secured.MapPost("/client-policy", SetClientPolicy).WithName("browserSetClientPolicy");
        secured.MapGet("/network-policy", GetNetworkPolicy).WithName("browserNetworkPolicy");
        secured.MapPost("/network-policy", SetNetworkPolicy).WithName("browserSetNetworkPolicy");
        secured.MapGet("/scope-names", ScopeNames).WithName("browserScopeNames");
        secured.MapGet("/repository-choices", RepositoryChoices).WithName("browserRepositoryChoices");
        MapGroups(secured);
        MapContexts(secured);
        MapRepositoryAccess(secured);
        MapSignInConnections(secured);
        MapProvisioning(secured);
        MapSearch(secured);
        MapSources(secured);
        MapSecurity(secured);
        MapDependencies(secured);
        MapAi(secured);
        MapIntegrations(secured);
        MapAudit(secured);
    }

    private const string SignInLimit = "browser-sign-in";

    // Workspace existence, name and sign-in method labels are public on its host; nothing about the actor or its memberships is.
    // Methods lead with the preferred connection, then follow by name.
    private static async Task<IResult> SignIn(HttpContext context, [FromServices] IAuthenticationSessions sessions,
        CancellationToken cancellationToken)
    {
        var workspace = await sessions.GetSignInAsync(WebApiSecurity.Workspace(context), cancellationToken);
        if (workspace is null) return WebApiSecurity.Failure(FailureCode.NotFound, "The workspace is not available.");
        return TypedResults.Ok(new BrowserSignIn
        {
            Name = workspace.Name,
            Methods = workspace.Connections
                .Select(x => new BrowserSignInMethod { ConnectionId = x.ConnectionId, Label = x.Name, Kind = BrowserSignInKind.Oidc })
                .ToArray()
        });
    }

    // The finder host resolves a slug or a previous slug to the workspace's current address; workspace existence is public.
    private static IResult Find(string slug, HttpContext context, [FromServices] IWorkspaceOrigins origins) =>
        context.Features.Get<RequestHost>()?.Kind == RequestHostKind.Finder && origins.Find(slug.ToLowerInvariant()) is { } origin
            ? TypedResults.Ok(new BrowserWorkspaceAddress { Origin = origin.AbsoluteUri })
            : WebApiSecurity.Failure(FailureCode.NotFound, "No workspace has this address.");

    private static async Task<IResult> Session(HttpContext context, [FromServices] IAuthenticationSessions sessions,
        [FromServices] IAntiforgery antiforgery, [FromServices] IWorkspaceOrigins origins, CancellationToken cancellationToken)
    {
        var current = await sessions.GetBrowserContextAsync(WebApiSecurity.Session(context), WebApiSecurity.Workspace(context),
            cancellationToken);
        if (current is null) return WebApiSecurity.Failure(FailureCode.Unauthenticated, "A current browser session is required.");
        var session = current.Session;
        return TypedResults.Ok(new BrowserSession
        {
            ActorId = session.Reference.ActorId,
            SessionId = session.Reference.SessionId,
            ConnectionId = session.Reference.ConnectionId,
            SecurityContext = $"{session.Reference.SessionId:N}:{BrowserMapping.Revision(session.SessionRevision)}:{BrowserMapping.Revision(session.ActorSecurityRevision)}",
            ExpiresAt = session.ExpiresAt,
            SingleTenant = current.SingleTenant,
            TenantId = WebApiSecurity.Workspace(context),
            Workspaces = current.Workspaces
                .Select(x => new BrowserWorkspace { TenantId = x.TenantId, Name = x.Name, Origin = origins.Origin(x.Slug).AbsoluteUri })
                .ToArray(),
            Standing = current.Standing is { } standing ? BrowserMapping.Standing(standing) : null,
            DisplayName = current.DisplayName,
            Email = current.Email,
            FinderOrigin = origins.FinderOrigin?.AbsoluteUri,
            AntiforgeryToken = antiforgery.GetAndStoreTokens(context).RequestToken!
        });
    }

    private static async Task<Ok<BrowserTenantSlugChanged>> ChangeTenantSlug(BrowserTenantSlug request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, [FromServices] IWorkspaceOrigins origins,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeTenantSlugRequest { Slug = request.Slug }, WebApiSecurity.Authority(context),
            cancellationToken);
        return TypedResults.Ok(new BrowserTenantSlugChanged { Slug = result.Slug, Origin = origins.Origin(result.Slug).AbsoluteUri });
    }

    private static async Task<NoContent> Logout(HttpContext context,
        [FromServices] IAuthenticationSessions sessions, CancellationToken cancellationToken)
    {
        await sessions.RevokeAsync(WebApiSecurity.Session(context), WebApiSecurity.Origin(context), cancellationToken);
        await context.SignOutAsync(AuthenticationIdentity.BrowserScheme);
        context.Response.Cookies.Delete(WebApiSecurity.CsrfCookie,
            new() { Secure = true, HttpOnly = true, Path = "/", SameSite = SameSiteMode.Strict });
        return TypedResults.NoContent();
    }

    private static async Task<Ok<BrowserTenantOverview>> Overview(HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var response = await gateway.InvokeAsync(new GetTenantAccessRequest(), WebApiSecurity.Authority(context), cancellationToken);
        var result = response.Access;
        return TypedResults.Ok(new BrowserTenantOverview
        {
            TenantId = result.TenantId,
            Name = result.TenantName,
            AccessRevision = BrowserMapping.Revision(result.TenantAccessRevision),
            Permissions = Corfedo.Contracts.Authorization.PermissionNames.Of(result.Permissions),
            SearchDiagnosticsAllowed = response.SearchDiagnosticsAllowed,
            SearchDiagnostics = response.SearchDiagnostics is { } setting ? (BrowserSearchDiagnosticsSetting)setting : null,
            ShowNetworkAddresses = response.ShowNetworkAddresses,
            CredentialMasking = response.CredentialMasking is { } masking
                ? new() { Enabled = masking.Enabled, Forced = masking.Forced }
                : null,
            AuditRetention = response.AuditRetention is { } audit ? new() { Retention = audit.Retention } : null,
            BaseRepositoryRole = (BrowserBaseRepositoryRole)response.BaseRepositoryRole,
            RepositoryPermissions = Corfedo.Contracts.Authorization.PermissionNames.Of(response.RepositoryPermissions)
        });
    }

    private static async Task<Ok<BrowserSearchDiagnosticsChange>> ChangeSearchDiagnostics(
        BrowserSearchDiagnosticsChange request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeSearchDiagnosticsRequest { Setting = (TenantSearchDiagnostics)request.Setting },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserSearchDiagnosticsChange { Setting = (BrowserSearchDiagnosticsSetting)result.Setting });
    }

    // Omitted kinds search every kind.
    private static async Task<Ok<BrowserDirectoryPage>> Directory([FromQuery(Name = "q")] string? query,
        [FromQuery(Name = "kind")] BrowserDirectoryKind[]? kinds, string? cursor, int? limit, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var page = await gateway.InvokeAsync(
            new SearchDirectoryRequest { Query = query, Kinds = DirectoryKindsOf(kinds, DirectoryKinds.All), Cursor = cursor, Limit = limit ?? 50 },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(DirectoryPage(page.Entries, page.NextCursor));
    }

    private static DirectoryKinds DirectoryKindsOf(BrowserDirectoryKind[]? kinds, DirectoryKinds omitted) =>
        kinds is not { Length: > 0 } ? omitted : kinds.Aggregate(DirectoryKinds.None, (all, kind) => all | kind switch
        {
            BrowserDirectoryKind.User => DirectoryKinds.Users,
            BrowserDirectoryKind.ServiceAccount => DirectoryKinds.ServiceAccounts,
            _ => DirectoryKinds.Groups
        });

    private static BrowserDirectoryPage DirectoryPage(IReadOnlyList<DirectoryEntry> entries, string? nextCursor) => new()
    {
        Entries = entries.Select(x => new BrowserDirectoryEntry { Kind = (BrowserDirectoryKind)x.Kind, Id = x.Id, Name = x.Name }).ToArray(),
        NextCursor = nextCursor
    };

    private static async Task<Ok<BrowserAccessChanged>> ChangeMember(Guid actorId,
        BrowserMemberChange request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeMembershipRequest
        {
            ActorId = actorId,
            Role = BrowserMapping.Role(request.Role),
            State = BrowserMapping.State(request.State),
            ExpectedAccessRevision = BrowserMapping.Revision(request.ExpectedAccessRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAccessChanged { AccessRevision = BrowserMapping.Revision(result.AccessRevision) });
    }

    private static async Task<Ok<BrowserAccessChanged>> RemoveMember(Guid actorId,
        BrowserMemberRemove request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new RemoveMemberRequest
        {
            ActorId = actorId,
            ExpectedAccessRevision = BrowserMapping.Revision(request.ExpectedAccessRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAccessChanged { AccessRevision = BrowserMapping.Revision(result.AccessRevision) });
    }

    private static async Task<Ok<BrowserAccessChanged>> AllowMemberRejoin(Guid actorId,
        BrowserMemberRemove request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new AllowMemberRejoinRequest
        {
            ActorId = actorId,
            ExpectedAccessRevision = BrowserMapping.Revision(request.ExpectedAccessRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAccessChanged { AccessRevision = BrowserMapping.Revision(result.AccessRevision) });
    }

    private static async Task<Created<BrowserApiKeyCreated>> CreatePersonalApiKey(
        BrowserPersonalApiKeyCreate request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var key = (await gateway.InvokeAsync(new CreatePersonalApiKeyRequest
        {
            Label = request.Label,
            Capabilities = request.Capabilities,
            RepositorySelection = BrowserMapping.Selection(request.RepositorySelection),
            ExpiresAt = request.ExpiresAt,
            PublicKey = request.PublicKey,
            Networks = request.Networks
        }, WebApiSecurity.Authority(context), cancellationToken)).Key;
        return TypedResults.Created($"/web-api/client-connections/{key.ClientConnectionId}", BrowserMapping.ApiKey(key));
    }

    private static async Task<Created<BrowserApiKeyCreated>> CreateServiceAccountApiKey(Guid actorId,
        BrowserServiceAccountApiKeyCreate request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var key = (await gateway.InvokeAsync(new CreateServiceAccountApiKeyRequest
        {
            ActorId = actorId,
            Label = request.Label,
            Capabilities = request.Capabilities,
            RepositorySelection = BrowserMapping.Selection(request.RepositorySelection),
            ExpiresAt = request.ExpiresAt,
            PublicKey = request.PublicKey,
            Networks = request.Networks
        }, WebApiSecurity.Authority(context), cancellationToken)).Key;
        return TypedResults.Created($"/web-api/client-connections/{key.ClientConnectionId}", BrowserMapping.ApiKey(key));
    }

    private static async Task<Ok<BrowserApiKeyKeysChanged>> ReplaceApiKeyPublicKeys(Guid clientConnectionId,
        BrowserApiKeyPublicKeysReplace request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ReplaceApiKeyPublicKeysRequest
        {
            ClientConnectionId = clientConnectionId,
            RetainKeyIds = request.RetainKeyIds,
            AddPublicKeys = request.AddPublicKeys,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserApiKeyKeysChanged
        {
            ClientConnectionId = result.ClientConnectionId,
            KeyIds = result.KeyIds,
            Revision = BrowserMapping.Revision(result.Revision)
        });
    }

    private static async Task<Ok<BrowserApiKeyNetworksChanged>> SetApiKeyNetworks(Guid clientConnectionId,
        BrowserApiKeyNetworksSet request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetApiKeyNetworksRequest
        {
            ClientConnectionId = clientConnectionId,
            Networks = request.Networks,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserApiKeyNetworksChanged
        {
            ClientConnectionId = result.ClientConnectionId,
            Networks = result.Networks,
            Revision = BrowserMapping.Revision(result.Revision)
        });
    }

    private static async Task<Ok<BrowserApiKeyRepositoryPage>> ApiKeyRepositoryChoices(
        Guid? actorId, string[] capabilities, string? q, string? cursor, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var page = await gateway.InvokeAsync(
            new ListApiKeyRepositoryChoicesRequest { ActorId = actorId, Capabilities = capabilities, Query = q, Cursor = cursor },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserApiKeyRepositoryPage
        {
            Repositories = page.Repositories
                .Select(x => new BrowserApiKeyRepositoryChoice { RepositoryId = BrowserMapping.Revision(x.RepositoryId), Name = x.Name })
                .ToArray(),
            NextCursor = page.NextCursor,
            HiddenRepositoryCount = page.HiddenRepositoryCount
        });
    }

    private static async Task<Ok<BrowserApiKeyRepositoryCheckResult>> CheckApiKeyRepositories(
        BrowserApiKeyRepositoryCheck request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CheckApiKeyRepositoriesRequest
        {
            ActorId = request.ActorId,
            Capabilities = request.Capabilities,
            RepositoryIds = request.RepositoryIds.Select(BrowserMapping.Revision).ToArray()
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserApiKeyRepositoryCheckResult
        {
            UnavailableRepositoryIds = result.UnavailableRepositoryIds.Select(BrowserMapping.Revision).ToArray()
        });
    }

    private static async Task<Ok<BrowserScopeNamePage>> ScopeNames(string? prefix,
        BrowserScopeNameTarget? target, int? limit, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var page = await gateway.InvokeAsync(new LookupScopeNamesRequest
        {
            Prefix = prefix ?? "",
            Target = (ScopeNameTarget)(target ?? BrowserScopeNameTarget.Repositories),
            Limit = limit ?? 20
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserScopeNamePage
        {
            Matches = page.Matches.Select(x => x switch
            {
                RepositoryNameSuggestion repository => new BrowserScopeName
                {
                    Kind = BrowserScopeNameKind.Repository,
                    Name = repository.Name,
                    RepositoryId = BrowserMapping.Revision(repository.RepositoryId),
                    Provider = repository.Provider,
                    ForgeHost = repository.ForgeHost
                },
                ContextNameSuggestion saved => new BrowserScopeName
                {
                    Kind = BrowserScopeNameKind.Context,
                    Name = saved.Name,
                    ContextId = saved.ContextId,
                    Owner = BrowserSearchMapping.As<BrowserContextOwner>(saved.Owner)
                },
                OwnerNameSuggestion owner => new BrowserScopeName
                {
                    Kind = BrowserScopeNameKind.Owner,
                    Name = owner.Name,
                    RepositoryCount = owner.RepositoryCount
                },
                _ => throw new InvalidOperationException("Unknown scope name suggestion.")
            }).ToArray()
        });
    }

    private static async Task<Ok<BrowserRepositoryChoicePage>> RepositoryChoices(
        [FromQuery(Name = "q")] string? query, BrowserRepositoryListAccess? access, string? cursor, int? limit, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var page = await gateway.InvokeAsync(new ListRepositoryChoicesRequest
        {
            Query = query,
            Permission = BrowserMapping.Permission(access),
            Cursor = cursor,
            Limit = limit ?? 50
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserRepositoryChoicePage
        {
            Repositories = page.Repositories.Select(BrowserMapping.RepositoryChoice).ToArray(),
            NextCursor = page.NextCursor
        });
    }

    private static async Task<Ok<BrowserServiceAccountPage>> ServiceAccounts(
        int? limit, string? cursor, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var page = await gateway.InvokeAsync(new ListServiceAccountsRequest { Limit = limit ?? 50, Cursor = cursor },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserServiceAccountPage
        {
            ServiceAccounts = page.ServiceAccounts.Select(BrowserMapping.ServiceAccount).ToArray(),
            NextCursor = page.NextCursor
        });
    }

    private static async Task<Ok<BrowserServiceAccount>> ServiceAccount(Guid actorId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetServiceAccountRequest { ActorId = actorId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserMapping.ServiceAccount(result.ServiceAccount));
    }

    private static async Task<Created<BrowserServiceAccount>> CreateServiceAccount(
        BrowserServiceAccountCreate request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var account = (await gateway.InvokeAsync(new CreateServiceAccountRequest
        {
            Name = request.Name,
            Description = request.Description,
            TenantRoles = request.TenantRoles?.Select(BrowserMapping.Role).ToArray()!,
            RepositoryReaderIds = request.RepositoryReaderIds?.Select(BrowserMapping.Revision).ToArray()!
        }, WebApiSecurity.Authority(context), cancellationToken)).ServiceAccount;
        return TypedResults.Created($"/web-api/service-accounts/{account.ActorId}", BrowserMapping.ServiceAccount(account));
    }

    private static async Task<Ok<BrowserServiceAccount>> ChangeServiceAccount(Guid actorId,
        BrowserServiceAccountChange request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeServiceAccountRequest
        {
            ActorId = actorId,
            Name = request.Name,
            Description = request.Description,
            State = BrowserMapping.State(request.State),
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision),
            TenantRoles = request.TenantRoles?.Select(BrowserMapping.Role).ToArray()!,
            RepositoryReaderIds = request.RepositoryReaderIds?.Select(BrowserMapping.Revision).ToArray()!
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserMapping.ServiceAccount(result.ServiceAccount));
    }

    private static async Task<Ok<BrowserApiKeyPolicy>> GetApiKeyPolicy(
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetApiKeyPolicyRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserMapping.ApiKeyPolicy(result.Policy));
    }

    private static async Task<Ok<BrowserApiKeyPolicy>> SetTenantApiKeyPolicy(
        BrowserTenantApiKeyPolicySet request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = (await gateway.InvokeAsync(new SetTenantApiKeyPolicyRequest
        {
            PersonalApiKeys = (TenantApiKeySetting)request.PersonalApiKeys,
            PersonalMaxLifetimeDays = request.PersonalMaxLifetimeDays,
            ServiceMaxLifetimeDays = request.ServiceMaxLifetimeDays,
            ExpectedRevision = BrowserMapping.RevisionOrZero(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken)).Policy;
        return TypedResults.Ok(BrowserMapping.ApiKeyPolicy(result));
    }

    private static async Task<Ok<BrowserMemberApiKeyPolicyChanged>> SetMemberApiKeyPolicy(
        Guid actorId, BrowserMemberApiKeyPolicySet request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetMemberApiKeyPolicyRequest
        {
            ActorId = actorId,
            PersonalApiKeys = (PersonalApiKeyOverride)request.PersonalApiKeys,
            ExpectedAccessRevision = BrowserMapping.Revision(request.ExpectedAccessRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserMemberApiKeyPolicyChanged
        {
            ActorId = result.ActorId,
            PersonalApiKeys = (BrowserPersonalApiKeyOverride)result.PersonalApiKeys,
            AccessRevision = BrowserMapping.Revision(result.AccessRevision)
        });
    }

    private static async Task<Ok<BrowserPersonalApiKeyPolicy>> PersonalApiKeyPolicy(
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var policy = (await gateway.InvokeAsync(new GetPersonalApiKeyPolicyRequest(), WebApiSecurity.Authority(context),
            cancellationToken)).Policy;
        return TypedResults.Ok(new BrowserPersonalApiKeyPolicy
        {
            Enabled = policy.Enabled,
            DefaultLifetime = policy.DefaultLifetime,
            MaximumLifetime = policy.MaximumLifetime
        });
    }

    private static async Task<Ok<BrowserClientConnectionPage>> ClientConnections(
        BrowserClientConnectionScope? scope, BrowserClientConnectionKind? kind, Guid? actorId, int? limit, string? cursor, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListClientConnectionsRequest
        {
            Scope = BrowserMapping.Scope(scope ?? BrowserClientConnectionScope.Own),
            Kind = kind is { } filter ? BrowserMapping.Kind(filter) : null,
            ActorId = actorId,
            Limit = limit ?? 50,
            Cursor = cursor
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserClientConnectionPage
        {
            NextCursor = result.NextCursor,
            Connections = result.Connections.Select(BrowserMapping.Connection).ToArray()
        });
    }

    private static async Task<Ok<BrowserClientConnectionRevoked>> RevokeClientConnection(
        Guid clientConnectionId, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new RevokeClientConnectionRequest { ClientConnectionId = clientConnectionId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserClientConnectionRevoked
        {
            ClientConnectionId = result.ClientConnectionId,
            Revoked = result.Revoked,
            Revision = BrowserMapping.Revision(result.Revision)
        });
    }

    private static async Task<Ok<BrowserClientAccess>> GetClientAccess(
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var access = await gateway.InvokeAsync(new GetClientAccessRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserClientAccess
        {
            ApiEnabled = access.ApiEnabled,
            McpEnabled = access.McpEnabled,
            McpClients = (BrowserMcpClientSelection)access.McpClients,
            SelectedCatalogueClients = access.SelectedCatalogueClients,
            CustomClientsSelected = access.CustomClientsSelected
        });
    }

    private static async Task<Ok<BrowserClientPolicy>> GetClientPolicy(
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var policy = await ClientPolicyAsync(context, gateway, cancellationToken);
        return TypedResults.Ok(policy);
    }

    private static async Task<Ok<BrowserClientPolicy>> SetClientPolicy(
        BrowserClientPolicySet request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        await gateway.InvokeAsync(new SetClientPolicyRequest
        {
            ApiAccess = (ChannelAccess)request.ApiAccess,
            ApiGroups = request.ApiGroups,
            McpAccess = (ChannelAccess)request.McpAccess,
            McpGroups = request.McpGroups,
            McpClients = (McpClientSelection)request.McpClients,
            SelectedMcpClients = request.SelectedMcpClients,
            ExpectedRevision = BrowserMapping.RevisionOrZero(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        var policy = await ClientPolicyAsync(context, gateway, cancellationToken);
        return TypedResults.Ok(policy);
    }

    private static async Task<Ok<BrowserNetworkPolicy>> GetNetworkPolicy(
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetNetworkPolicyRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(NetworkPolicy(result.Policy, result.CurrentAddress));
    }

    private static async Task<Ok<BrowserNetworkPolicy>> SetNetworkPolicy(
        BrowserNetworkPolicySet request, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetNetworkPolicyRequest
        {
            Networks = request.Networks,
            ExpectedRevision = BrowserMapping.RevisionOrZero(request.ExpectedRevision)
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(NetworkPolicy(result.Policy, ShownAddress(WebApiSecurity.Authority(context).Provenance.NetworkAddress)));
    }

    // An IPv4 client of a dual-stack listener is shown as its IPv4 address, as the get operation shows it.
    private static string? ShownAddress(string? text) => System.Net.IPAddress.TryParse(text, out var address) && address.IsIPv4MappedToIPv6
        ? address.MapToIPv4().ToString() : text;

    private static BrowserNetworkPolicy NetworkPolicy(NetworkPolicyView policy, string? currentAddress) => new()
    {
        Networks = policy.Networks,
        Revision = BrowserMapping.Revision(policy.Revision),
        CurrentAddress = currentAddress
    };

    private static async Task<BrowserClientPolicy> ClientPolicyAsync(HttpContext context, IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetClientPolicyRequest(), WebApiSecurity.Authority(context), cancellationToken);
        var policy = result.Policy;
        static BrowserClientAccessGroup[] Groups(IReadOnlyList<ClientAccessGroup> groups) =>
            groups.Select(x => new BrowserClientAccessGroup { GroupId = x.GroupId, Name = x.Name }).ToArray();
        return new()
        {
            ApiAccess = (BrowserChannelAccess)policy.ApiAccess,
            ApiGroups = Groups(policy.ApiGroups),
            McpAccess = (BrowserChannelAccess)policy.McpAccess,
            McpGroups = Groups(policy.McpGroups),
            McpClients = (BrowserMcpClientSelection)policy.McpClients,
            SelectedMcpClients = policy.SelectedMcpClients,
            Revision = BrowserMapping.Revision(policy.Revision),
            Catalogue = policy.Catalogue
                .Select(x => new BrowserClientCatalogueItem { Name = x.Name, DisplayName = x.DisplayName, ClientIds = x.ClientIds })
                .ToArray(),
            CallerGroups = result.CallerGroups
        };
    }
}
