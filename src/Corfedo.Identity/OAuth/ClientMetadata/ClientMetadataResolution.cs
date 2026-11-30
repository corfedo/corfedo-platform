using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Identity.OAuth.Issuer;
using Corfedo.Identity.OAuth.Issuer.Interaction;
using Corfedo.Identity.OAuth.Validation;
using Corfedo.Runtime.Audit;
using Corfedo.Identity.ClientConnections;
using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Hosting;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Corfedo.Identity.OAuth.ClientMetadata;

/// <summary>
/// Resolves URL client identifiers before the framework validates the client. A validated document is materialized as a public native
/// application row (redirect URIs, PKCE, code and refresh permissions, DPoP requirement) and refetched when its cache lifetime ends;
/// every built-in client, redirect, permission, PKCE and token-presenter check then applies to that row unchanged.
/// <list type="bullet">
/// <item>Authorization endpoint: the workspace policy is checked before anything is fetched or written. An unknown client is resolved
/// only for a signed-in browser (anonymous browsers are sent to sign-in first) and only within the new-client limits. A stale document
/// is never used.</item>
/// <item>Token endpoint: only clients with a row; when a refetch fails, the last valid document stays usable for a bounded time.</item>
/// <item>A refetched document whose <c>client_id</c> names another URL revokes the client's connections in every workspace, and the last valid
/// document is not used.</item>
/// </list>
/// </summary>
internal sealed class ClientMetadataResolution(ClientMetadataFetcher fetcher, NewClientLimits limits, ClientMetadataMetrics metrics,
    IOpenIddictApplicationManager applications, CorfedoDbContext db, ClientMetadataOptions options, HostingOptions hosting, TimeProvider time, AuditLog audit,
    ClientConnectionRevocation revocation) :
    IOpenIddictServerHandler<ProcessAuthenticationContext>, IOpenIddictServerHandler<HandleConfigurationRequestContext>
{
    internal const string ExpiresProperty = "cimd_expires_at";
    internal const string FetchedProperty = "cimd_fetched_at";
    internal const string HashProperty = "cimd_hash";
    // The framework's validation message for a second application with an existing client identifier (OpenIddict ID2111).
    private const string DuplicateClientId = "An application with the same client identifier already exists.";
    private const string ClientIdIndex = "IX_applications_ClientId";

    /// <summary>
    /// Resolves a cached authorization request (<c>request_uri</c>) once the framework has restored its parameters; the request the cache
    /// was created from was resolved before client validation.
    /// </summary>
    internal sealed class CachedRequest(ClientMetadataResolution resolution) : IOpenIddictServerHandler<ProcessAuthenticationContext>
    {
        public ValueTask HandleAsync(ProcessAuthenticationContext context) =>
            context.EndpointType == OpenIddictServerEndpointType.Authorization && !string.IsNullOrEmpty(context.Request.RequestUri)
                ? new(resolution.ResolveAsync(context)) : ValueTask.CompletedTask;
    }

    public ValueTask HandleAsync(ProcessAuthenticationContext context) =>
        context.EndpointType == OpenIddictServerEndpointType.Authorization && !string.IsNullOrEmpty(context.Request.RequestUri)
            ? ValueTask.CompletedTask : new(ResolveAsync(context));

    private async Task ResolveAsync(ProcessAuthenticationContext context)
    {
        if (!options.Enabled || context.EndpointType is not (OpenIddictServerEndpointType.Authorization or OpenIddictServerEndpointType.Token)) return;
        var clientId = context.Request.ClientId;
        if (clientId is null || !clientId.StartsWith("https://", StringComparison.Ordinal)) return;
        var authorization = context.EndpointType == OpenIddictServerEndpointType.Authorization;
        var cancellationToken = context.CancellationToken;
        // Client identifier and document failures are invalid_client at both endpoints; nothing redirects to the client.
        if (!ClientIdentifiers.IsClientIdUrl(clientId))
        {
            context.Reject(Errors.InvalidClient, "The client identifier is not a valid client metadata URL.");
            return;
        }
        // A client on one of the installation's own hosts would share identifiers with its issuers and resources.
        if (hosting.Serves(new Uri(clientId).IdnHost))
        {
            context.Reject(Errors.InvalidClient, "The client identifier names a host of this installation.");
            return;
        }
        var http = context.Transaction.GetHttpRequest();
        var host = WorkspaceIssuer.Host(context.Transaction);
        if (authorization)
        {
            if (http is null || host is null || context.Request.GetResources() is not [var resource]
                || resource != WorkspaceResources.Api(host.Origin).AbsoluteUri && resource != WorkspaceResources.Mcp(host.Origin).AbsoluteUri)
            {
                context.Reject(Errors.InvalidRequest, "Request the workspace's API or MCP resource.");
                return;
            }
            if (!await AdmittedAsync(host, clientId, resource, cancellationToken))
            {
                // Denials are audited for signed-in browsers only, so anonymous requests cannot cause writes. The identity scope writes no
                // tenant audit without a connection change, so the event is installation-wide and names the workspace in its detail.
                if (await SessionAsync(http, host, cancellationToken) is { } signedIn)
                    await AuditAsync(AuditActions.ClientNotAllowed.For(AuditRef.Client(clientId), new() { Workspace = host.Tenant, Resource = resource }),
                        http, signedIn, cancellationToken);
                context.Reject(Errors.InvalidRequest, "This workspace does not allow this client for the requested resource.");
                return;
            }
        }

        var now = time.GetUtcNow();
        var application = await applications.FindByClientIdAsync(clientId, cancellationToken);
        var properties = application is null ? null : await applications.GetPropertiesAsync(application, cancellationToken);
        if (Read(properties, ExpiresProperty) > now) return;
        metrics.Missed();
        SessionReference? session = null;
        if (application is null)
        {
            // A valid code or refresh token always has an application row, so the token endpoint never resolves an unknown client.
            if (!authorization)
            {
                context.Reject(Errors.InvalidClient, "The client is not known.");
                return;
            }
            session = await SessionAsync(http!, host!, cancellationToken);
            if (session is null)
            {
                await BeginSignInAsync(context, http!, host!);
                return;
            }
            if (!await limits.AdmitAsync(db, http!.HttpContext.Connection.RemoteIpAddress, cancellationToken))
            {
                context.Reject(Errors.InvalidRequest, "Too many new clients were resolved recently; try again later.");
                return;
            }
        }

        var result = await fetcher.FetchAsync(clientId, cancellationToken);
        if (result.Kind != FetchFailure.RateLimited) metrics.Fetched();
        if (result.Document is not { } document)
        {
            metrics.Failed(result.Kind!.Value);
            // The URL no longer identifies this client, so nothing issued under it stays usable.
            if (result.Kind == FetchFailure.ClientIdMismatch && application is not null) await RevokeConnectionsAsync(clientId, http, cancellationToken);
            // Code exchange and refresh continue on the last valid document for a bounded time; authorization always needs a current one.
            else if (!authorization && Read(properties, FetchedProperty) + options.MaximumStaleness > now) return;
            context.Reject(Errors.InvalidClient, "The client metadata document could not be used: " + result.Failure + ".");
            return;
        }
        if (application is null) await CreateAsync(document, result.CacheLifetime, now, http, session!, cancellationToken);
        else if (await UpdateAsync(application, document, result.CacheLifetime, now, cancellationToken)
            && (properties!.TryGetValue(HashProperty, out var previous) ? previous.GetString() : null) != document.Hash)
            await AuditAsync(AuditActions.ClientDocumentChanged.For(AuditRef.Client(clientId), new() { Hash = document.Hash }), http,
                authorization ? await SessionAsync(http!, host!, cancellationToken) : null, cancellationToken);
    }

    public ValueTask HandleAsync(HandleConfigurationRequestContext context)
    {
        if (options.Enabled) context.Metadata["client_id_metadata_document_supported"] = true;
        return ValueTask.CompletedTask;
    }

    private async Task<bool> AdmittedAsync(RequestHost host, string clientId, string resource, CancellationToken cancellationToken)
    {
        var policy = await db.AcrossTenants(db.ClientPolicies).AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == host.Tenant, cancellationToken);
        // Who the browser is does not matter yet: a channel open to selected groups is checked again at consent.
        return WorkspaceClientPolicy.Denial(policy, clientId, resource, inSelectedGroup: null) is null;
    }

    // The browser's current session on this workspace; null for an anonymous browser.
    private static async Task<SessionReference?> SessionAsync(HttpRequest request, RequestHost host, CancellationToken cancellationToken) =>
        await BrowserSessions.ReadAsync(request.HttpContext) is { } session
        && await request.HttpContext.RequestServices.GetRequiredService<IAuthenticationSessions>().GetAsync(session, host.Tenant, cancellationToken) is not null
            ? session : null;

    // The sign-in returns to this authorization request; the client's redirect URI is used only after the document is resolved.
    private static async Task BeginSignInAsync(ProcessAuthenticationContext context, HttpRequest request, RequestHost host)
    {
        if (context.Request.HasPromptValue(PromptValues.None))
        {
            context.Reject(Errors.LoginRequired, "Sign-in is required.");
            return;
        }
        var start = await request.HttpContext.RequestServices.GetRequiredService<BrowserSignIn>().PrepareAsync(request, host.Tenant, context.CancellationToken);
        if (start is null)
        {
            context.Reject(Errors.InvalidRequest, "No sign-in method is available for this workspace.");
            return;
        }
        if (!start.Returnable)
        {
            context.Reject(Errors.InvalidRequest, BrowserSignIn.TooLong);
            return;
        }
        if (start.Scheme is { } scheme)
            await request.HttpContext.ChallengeAsync(scheme, OidcAuthentication.ChallengeProperties(start.ReturnPath, InvocationChannel.Issuer));
        else request.HttpContext.Response.Redirect(start.ChoicePath);
        context.HandleRequest();
    }

    private async Task CreateAsync(ClientMetadataDocument document, TimeSpan lifetime, DateTimeOffset fetchedAt, HttpRequest? http, SessionReference session,
        CancellationToken cancellationToken)
    {
        // A concurrent request may materialize the same client first; this request then continues on the stored row, which the framework
        // reads. The framework's uniqueness validation or the unique index reports the conflict; every other failure surfaces.
        try
        {
            await applications.CreateAsync(Descriptor(new(), document, lifetime, fetchedAt), cancellationToken);
        }
        catch (OpenIddictExceptions.ValidationException conflict) when (conflict.Results.All(x => x.ErrorMessage == DuplicateClientId))
        {
            Detach();
            return;
        }
        catch (DbUpdateException conflict) when (conflict.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: ClientIdIndex })
        {
            Detach();
            return;
        }
        metrics.Created();
        await AuditAsync(AuditActions.ClientResolved.For(AuditRef.Client(document.ClientId), new() { Hash = document.Hash }), http, session, cancellationToken);
    }

    // Whether this fetch was stored. The framework concurrency token detects a concurrent update; the row then keeps whichever fetch
    // started last.
    private async Task<bool> UpdateAsync(object application, ClientMetadataDocument document, TimeSpan lifetime, DateTimeOffset fetchedAt,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var descriptor = new OpenIddictApplicationDescriptor();
            await applications.PopulateAsync(descriptor, application, cancellationToken);
            try
            {
                await applications.UpdateAsync(application, Descriptor(descriptor, document, lifetime, fetchedAt), cancellationToken);
                return true;
            }
            catch (OpenIddictExceptions.ConcurrencyException) when (attempt == 0)
            {
                Detach();
                if (await applications.FindByClientIdAsync(document.ClientId, cancellationToken) is not { } current) return false;
                if (Read(await applications.GetPropertiesAsync(current, cancellationToken), FetchedProperty) >= fetchedAt) return false;
                application = current;
            }
        }
    }

    // Each connection is revoked in its own transaction, as the system actor; the audit event names the connection's workspace.
    private async Task RevokeConnectionsAsync(string clientId, HttpRequest? http, CancellationToken cancellationToken)
    {
        var source = AuditSource.OAuth(await audit.SystemActorAsync(db, cancellationToken), null, http?.HttpContext.RequestOrigin());
        var connections = await db.ClientConnectionsInScope().AsNoTracking()
            .Where(x => x.ClientId == clientId && db.ValidAuthorizationIds().Contains(x.AuthorizationId)).Select(x => x.ClientConnectionId)
            .ToListAsync(cancellationToken);
        foreach (var connection in connections)
            await revocation.RevokeAsync(connection, source, ConnectionRevocationCause.ClientIdMismatch, null, cancellationToken);
    }

    // Installation events recorded by the system actor, as operator changes to clients are. A signed-in authorization's browser session is the
    // credential; token-endpoint refetches have none.
    private async Task AuditAsync(AuditEntry entry, HttpRequest? http, SessionReference? session, CancellationToken cancellationToken)
    {
        audit.Append(db, AuditSource.OAuth(await audit.SystemActorAsync(db, cancellationToken), null, http?.HttpContext.RequestOrigin(),
            AuditCredentialKind.Session, session?.SessionId), entry);
        await db.SaveChangesAsync(cancellationToken);
    }

    // A failed write leaves the entity tracked with the rejected values (the store resets a conflicting update to Unchanged), and a later
    // query would return that instance instead of the stored row.
    private void Detach()
    {
        foreach (var entry in db.ChangeTracker.Entries<OpenIddictEntityFrameworkCoreApplication<Guid>>().ToList()) entry.State = EntityState.Detached;
    }

    private static DateTimeOffset? Read(IReadOnlyDictionary<string, JsonElement>? properties, string name) =>
        properties?.TryGetValue(name, out var value) == true ? value.GetDateTimeOffset() : null;

    // Loopback HTTP redirects are stored without their port, so the framework's native comparison admits any port at request time, also
    // for a redirect the document lists with a port.
    private static Uri Registered(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback && !uri.IsDefaultPort ? new UriBuilder(uri) { Port = -1 }.Uri : uri;

    internal static OpenIddictApplicationDescriptor Descriptor(OpenIddictApplicationDescriptor descriptor, ClientMetadataDocument document, TimeSpan lifetime,
        DateTimeOffset fetchedAt)
    {
        descriptor.ClientId = document.ClientId;
        descriptor.DisplayName = document.ClientName;
        descriptor.ClientType = ClientTypes.Public;
        descriptor.ApplicationType = ApplicationTypes.Native;
        descriptor.RedirectUris.Clear();
        foreach (var uri in document.RedirectUris) descriptor.RedirectUris.Add(Registered(new Uri(uri)));
        descriptor.Requirements.Clear();
        descriptor.Requirements.Add(Requirements.Features.ProofKeyForCodeExchange);
        if (document.DpopBound) descriptor.Requirements.Add(Requirements.Prefixes.Feature + "dpop");
        descriptor.Permissions.Clear();
        descriptor.Permissions.UnionWith([Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.ResponseTypes.Code,
            Permissions.GrantTypes.AuthorizationCode, .. ClientScopes.All.Select(x => Permissions.Prefixes.Scope + x)]);
        if (document.RefreshToken) descriptor.Permissions.UnionWith([Permissions.GrantTypes.RefreshToken, Permissions.Prefixes.Scope + Scopes.OfflineAccess]);
        descriptor.Properties[ExpiresProperty] = JsonSerializer.SerializeToElement(fetchedAt + lifetime);
        descriptor.Properties[FetchedProperty] = JsonSerializer.SerializeToElement(fetchedAt);
        descriptor.Properties[HashProperty] = JsonSerializer.SerializeToElement(document.Hash);
        return descriptor;
    }
}
