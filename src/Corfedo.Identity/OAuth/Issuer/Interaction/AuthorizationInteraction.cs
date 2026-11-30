using Corfedo.Contracts.Authorization;
using Corfedo.Identity.OAuth.Validation;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Hosting;
using Corfedo.Contracts.Identity;
using Corfedo.Runtime.Audit;
using Corfedo.Identity.ClientConnections;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Entities.System;
using Corfedo.Identity.OAuth.ClientMetadata;
using Corfedo.Runtime.Changes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Corfedo.Identity.OAuth.Issuer.Interaction;

public sealed record TenantOffer
{
    public required Guid TenantId { get; init; }
    public required string Name { get; init; }
    public bool ConsentReusable { get; init; }
    public bool RequiresAuthentication { get; init; }
}

public sealed record AuthorizationOffer
{
    public required string ClientName { get; init; }
    /// <summary>The host of a URL client identifier, shown next to the self-asserted name; null for other clients.</summary>
    public string? ClientHost { get; init; }
    public string? RedirectHost { get; init; }
    public required string Resource { get; init; }
    public required IReadOnlyList<string> Capabilities { get; init; }
    /// <summary>The host's workspace, or null when the actor cannot authorize this client there.</summary>
    public required TenantOffer? Workspace { get; init; }
    /// <summary>With no workspace: whether the reason is that the actor is in none of the groups the channel is open to.</summary>
    public bool GroupNotAllowed { get; init; }
    public required string Interaction { get; init; }
}

/// <summary>
/// The human decision for the request host's workspace. Client, redirect, resource and PKCE come from the framework-validated
/// request; the actor and upstream evidence come from the validated browser session; the tenant is the workspace of the request
/// host and is recorded on the resulting authorization. Nothing here reads a tenant from mutable browser state.
/// </summary>
public sealed class AuthorizationInteraction(OAuthRequestTransaction transaction, IAuthenticationSessions sessions,
    IOpenIddictApplicationManager applications, IOpenIddictAuthorizationManager authorizations, IDataProtectionProvider protection,
    OAuthSettings options, TimeProvider time, AuditLog audit)
{
    private const string Purpose = "Corfedo.OAuth.Interaction.v1";

    private sealed record InteractionState
    {
        public required Guid Id { get; init; }
        public required Guid SessionId { get; init; }
        public required string RequestHash { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }

    private sealed record LoginState
    {
        public required Guid ActorId { get; init; }
        public required Guid TenantId { get; init; }
        public required string RequestHash { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }

    public sealed record AuthenticationTransition
    {
        public required IReadOnlyList<Guid> Connections { get; init; }
        public required int MaxAgeSeconds { get; init; }
        public string? Acr { get; init; }
        public string? Amr { get; init; }
        public required string State { get; init; }
    }

    public async Task<AuthenticationTransition> AuthenticateAsync(SessionReference session, OpenIddictRequest request, RequestHost host,
        string interaction, CancellationToken cancellationToken)
    {
        var state = Unprotect(interaction);
        if (state is null || state.ExpiresAt <= time.GetUtcNow() || state.SessionId != session.SessionId || state.RequestHash != Hash(request))
        {
            throw new OperationFailure(FailureCode.InvalidArgument, "The authentication transition is not valid for this request.");
        }

        var (requested, resource) = ValidateRequest(request, host);
        var tenantId = host.Tenant;
        var current = await sessions.GetAsync(session, host.Tenant, cancellationToken)
            ?? throw new OperationFailure(FailureCode.Unauthenticated, "A current sign-in is required.");
        var candidate = (await CandidatesAsync(transaction.Db, current, tenantId, request.ClientId!, requested, resource, cancellationToken))
            .SingleOrDefault();
        if (candidate is null || !NeedsAuthentication(candidate.Deny))
        {
            throw new OperationFailure(FailureCode.PermissionDenied, "The workspace does not require an authentication transition.");
        }

        var continuation = new LoginState { ActorId = session.ActorId, TenantId = tenantId, RequestHash = Hash(request), ExpiresAt = state.ExpiresAt };
        return new()
        {
            Connections = candidate.LoginConnections,
            MaxAgeSeconds = (int)candidate.AllowedAge.TotalSeconds,
            Acr = candidate.RequiredAcr,
            Amr = candidate.RequiredAmr,
            State = protection.CreateProtector(Purpose + ".Login").Protect(JsonSerializer.Serialize(continuation)),
        };
    }

    public async Task<AuthorizationOffer> OfferAsync(SessionReference session, OpenIddictRequest request, RequestHost host,
        CancellationToken cancellationToken, string? loginState = null)
    {
        var (requested, resource) = ValidateRequest(request, host);
        var current = await sessions.GetAsync(session, host.Tenant, cancellationToken)
            ?? throw new OperationFailure(FailureCode.Unauthenticated, "A current sign-in is required.");
        var application = await applications.FindByClientIdAsync(request.ClientId!, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "Unknown client.");
        var candidates = await CandidatesAsync(transaction.Db, current, host.Tenant, request.ClientId!, requested, resource, cancellationToken);
        if (loginState is not null)
        {
            LoginState? continuation;
            try
            {
                continuation = JsonSerializer.Deserialize<LoginState>(protection.CreateProtector(Purpose + ".Login").Unprotect(loginState));
            }
            catch (Exception error) when (error is CryptographicException or JsonException or FormatException)
            {
                continuation = null;
            }

            if (continuation is null || continuation.ExpiresAt <= time.GetUtcNow() || continuation.ActorId != session.ActorId
                || continuation.RequestHash != Hash(request) || continuation.TenantId != host.Tenant)
            {
                throw new OperationFailure(FailureCode.InvalidArgument, "The authentication transition is not valid for this request.");
            }

            if (candidates.Length != 1 || candidates[0].Deny is not null)
            {
                throw new OperationFailure(FailureCode.PermissionDenied,
                    "The workspace authentication requirements were not satisfied. Start again from the application.");
            }
        }

        var ready = candidates.SingleOrDefault(x => x.Deny is null || NeedsAuthentication(x.Deny));
        var state = new InteractionState
        {
            Id = Guid.NewGuid(),
            SessionId = session.SessionId,
            RequestHash = Hash(request),
            ExpiresAt = time.GetUtcNow() + options.InteractionLifetime,
        };
        return new()
        {
            ClientName = await applications.GetDisplayNameAsync(application, cancellationToken) ?? request.ClientId!,
            Resource = resource,
            Capabilities = requested,
            ClientHost = ClientHost(request.ClientId),
            RedirectHost = RedirectHost(request.RedirectUri),
            Workspace = ready is null ? null : new TenantOffer
            {
                TenantId = ready.TenantId,
                Name = ready.Name,
                ConsentReusable = ready.ConsentReusable,
                RequiresAuthentication = NeedsAuthentication(ready.Deny),
            },
            GroupNotAllowed = ready is null && candidates.Any(x => x.Deny == ClientConnectionDenial.GroupNotAllowed),
            Interaction = protection.CreateProtector(Purpose).Protect(JsonSerializer.Serialize(state)),
        };
    }

    private static string? ClientHost(string? clientId) => ClientIdentifiers.IsClientIdUrl(clientId) ? new Uri(clientId!).Host : null;

    private static string? RedirectHost(string? redirectUri) => Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri) ? uri.Host : null;

    private static string? Redirect(string? redirectUri) => Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri) ? $"{uri.Scheme}://{uri.Host}" : null;

    /// <summary>The repositories eligible for the chosen capabilities, a page at a time.</summary>
    public async Task<(AuthorizationOffer Offer, RepositorySelectionPage Page)> RepositoriesAsync(SessionReference session,
        OpenIddictRequest request, RequestHost host, string interaction, IReadOnlyList<string> chosen, string? cursor, CancellationToken cancellationToken)
    {
        var (requested, resource) = ValidateRequest(request, host);
        var granted = chosen.Where(x => requested.Contains(x, StringComparer.Ordinal)).ToArray();
        var tenantId = host.Tenant;
        RequireInteraction(session, request, interaction);
        var current = await sessions.GetAsync(session, host.Tenant, cancellationToken)
            ?? throw new OperationFailure(FailureCode.Unauthenticated, "A current sign-in is required.");
        var candidate = (await CandidatesAsync(transaction.Db, current, tenantId, request.ClientId!, requested, resource, cancellationToken))
            .SingleOrDefault();
        if (candidate is null || candidate.Deny is not null)
        {
            throw new OperationFailure(FailureCode.PermissionDenied, "The workspace is not available to this client.");
        }

        var application = await applications.FindByClientIdAsync(request.ClientId!, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "Unknown client.");
        var page = await ConnectionRepositorySelection.ListAsync(transaction.Db, tenantId, session.ActorId, granted, null, cursor, null, cancellationToken);
        return (new()
        {
            ClientName = await applications.GetDisplayNameAsync(application, cancellationToken) ?? request.ClientId!,
            Resource = resource,
            ClientHost = ClientHost(request.ClientId),
            RedirectHost = RedirectHost(request.RedirectUri),
            Capabilities = requested,
            Interaction = interaction,
            Workspace = new() { TenantId = tenantId, Name = candidate.Name, ConsentReusable = candidate.ConsentReusable },
        }, page);
    }

    /// <summary>
    /// Creates the independent authorization, its connection binding, consent, audit and change-feed entry in the
    /// request transaction and returns the sign-in principal. Nothing commits until the authorization response does. The grant holds
    /// the chosen capabilities (<see cref="ConsentCapabilities.Grant"/>), not every requested one.
    /// </summary>
    public async Task<ClaimsPrincipal> CompleteAsync(SessionReference session, OpenIddictRequest request, RequestHost host, string interaction,
        IReadOnlyList<string> chosen, ResourceKindSelection selection, RequestOrigin origin, CancellationToken cancellationToken)
    {
        var (requested, resource) = ValidateRequest(request, host);
        var granted = ConsentCapabilities.Grant(requested, chosen);
        var tenantId = host.Tenant;
        var state = RequireInteraction(session, request, interaction);
        var now = time.GetUtcNow();
        var current = await sessions.GetAsync(session, host.Tenant, cancellationToken)
            ?? throw new OperationFailure(FailureCode.Unauthenticated, "A current sign-in is required.");
        var db = transaction.Db;

        await transaction.BeginAsync(cancellationToken);
        await transaction.LimitLockWaitAsync(cancellationToken);
        var member = await MemberIssuanceLock.AcquireAsync(db, tenantId, session.ActorId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.PermissionDenied, "The workspace is not available to this client.");
        // The session must still be current under the member lock: a restriction committed since it was read revoked it or advanced the
        // membership's credential revision.
        if (!await db.AuthenticationSessions.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AnyAsync(x => x.SessionId == session.SessionId
                && x.RevokedAt == null && x.CredentialRevision == member.CredentialRevision, cancellationToken))
        {
            throw new OperationFailure(FailureCode.Unauthenticated, "A current sign-in is required.");
        }

        await ClientRegistrationLock.RequireAuthorizationAsync(db, applications, request.ClientId!, cancellationToken);

        // Single completion: the second submit of the same interaction, on any replica, inserts nothing.
        var consumed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO oauth.authorization_interaction_uses ("InteractionId", "ExpiresAt")
            SELECT {state.Id}, {state.ExpiresAt} WHERE {state.ExpiresAt} > clock_timestamp()
            ON CONFLICT DO NOTHING
            """, cancellationToken);
        if (consumed != 1) throw new OperationFailure(FailureCode.Conflict, "This authorization has already been completed.");

        // A shared lock holds the workspace client policy steady until this decision commits. A first policy row written concurrently is
        // read, not locked: code exchange, refresh and admission evaluate it again, so a later change cannot leave effective authority behind.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT 1 FROM oauth.tenant_client_policies WHERE "TenantId" = {tenantId} FOR SHARE
            """, cancellationToken);
        var offer = (await CandidatesAsync(db, current, tenantId, request.ClientId!, granted, resource, cancellationToken)).SingleOrDefault();
        if (offer is null || offer.Deny is not null)
        {
            throw new OperationFailure(FailureCode.PermissionDenied, "The workspace is not available to this client.");
        }

        await ConnectionRepositorySelection.RequireAsync(db, tenantId, session.ActorId, granted, selection, cancellationToken);

        var application = await applications.FindByClientIdAsync(request.ClientId!, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "Unknown client.");
        var descriptor = new OpenIddictAuthorizationDescriptor
        {
            ApplicationId = await applications.GetIdAsync(application, cancellationToken),
            Subject = session.ActorId.ToString("D"),
            Status = Statuses.Valid,
            Type = AuthorizationTypes.Permanent,
            CreationDate = now,
        };
        foreach (var scope in granted) descriptor.Scopes.Add(scope);

        if (ClientIdentifiers.IsClientIdUrl(request.ClientId)) await ClientSecurityProfile.PinAsync(applications, application, descriptor, cancellationToken);
        var authorization = await authorizations.CreateAsync(descriptor, cancellationToken);
        var authorizationId = Guid.Parse((await authorizations.GetIdAsync(authorization, cancellationToken))!);

        var connection = new ClientConnection
        {
            ClientConnectionId = Guid.NewGuid(),
            AuthorizationId = authorizationId,
            TenantId = tenantId,
            ActorId = session.ActorId,
            ClientId = request.ClientId!,
            Resource = resource,
            Kind = ClientConnectionKind.Interactive,
            CapabilityCeiling = granted.ToArray(),
            UpstreamConnectionId = session.ConnectionId,
            UpstreamIdentityRevision = current.IdentityRevision,
            AuthenticatedAt = current.UpstreamAuthenticatedAt,
            AuthenticationContextClass = current.UpstreamAcr,
            AuthenticationMethods = current.UpstreamAmr.ToArray(),
            CreatedAt = now,
            CreatedByActorId = session.ActorId,
            AbsoluteExpiresAt = now + offer.AllowedLifetime,
            AuthenticationExpiresAt = current.UpstreamAuthenticatedAt + offer.AllowedAge,
            InactivityExpiresAt = now + offer.AllowedInactivity,
            CredentialRevision = member.CredentialRevision,
        };
        db.ClientConnections.Add(connection);
        ConnectionRepositorySelection.Store(db, connection, selection);
        if (!offer.ConsentReusable)
        {
            db.ClientConsents.Add(new()
            {
                ConsentId = Guid.NewGuid(),
                TenantId = tenantId,
                ActorId = session.ActorId,
                ClientId = request.ClientId!,
                Resource = resource,
                Capabilities = granted.ToArray(),
                GrantedAt = now,
            });
        }

        // The browser session is the credential that authorized the new connection; the connection is labelled with the app's name.
        var clientName = ClientCatalogue.DisplayName(request.ClientId!, await applications.GetDisplayNameAsync(application, cancellationToken))
            ?? request.ClientId!;
        audit.Append(db, AuditSource.OAuth(session.ActorId, tenantId, origin, AuditCredentialKind.Session, session.SessionId),
            AuditActions.ConnectionAuthorized.For(AuditRef.ClientConnection(connection.ClientConnectionId, clientName), new()
                {
                    Resource = resource,
                    Scopes = granted,
                    Repositories = selection.Mode == ResourceSelectionMode.All ? ConnectionRepositories.All : ConnectionRepositories.Selected,
                    SelectedRepositories = selection.Mode == ResourceSelectionMode.All ? null : selection.Ids.Count,
                    ExpiresAt = connection.AbsoluteExpiresAt!.Value,
                    AuthenticationExpiresAt = connection.AuthenticationExpiresAt!.Value,
                    InactivityExpiresAt = connection.InactivityExpiresAt!.Value,
                    ExistingConsent = offer.ConsentReusable,
                    Redirect = Redirect(request.RedirectUri),
                })
                .With(AuditReferenceRole.Client, AuditRef.Client(request.ClientId!, clientName))
                .With(AuditReferenceRole.Connection, AuditRef.SignInConnection(session.ConnectionId, offer.SignInConnectionName))
                .WithTime(now));
        ChangeFeed.Record(db, ChangeKind.ClientConnection, tenantId, connection.ClientConnectionId, connection.Revision);
        await transaction.SaveAsync();

        var principal = new ClaimsPrincipal(new ClaimsIdentity("Corfedo", Claims.Name, Claims.Role));
        principal.SetClaim(Claims.Subject, session.ActorId.ToString("D")).SetScopes(granted).SetResources(resource)
            .SetAuthorizationId(authorizationId.ToString("D"));
        principal.SetDestinations(_ => [Destinations.AccessToken]);
        return principal;
    }

    private sealed record Candidate
    {
        public required Guid TenantId { get; init; }
        public required string Name { get; init; }
        public required bool ConsentReusable { get; init; }
        public required ClientConnectionDenial? Deny { get; init; }
        public required TimeSpan AllowedAge { get; init; }
        public required TimeSpan AllowedLifetime { get; init; }
        public required TimeSpan AllowedInactivity { get; init; }
        public required Guid[] LoginConnections { get; init; }
        /// <summary>The name of the sign-in connection the session used, when the workspace allows it.</summary>
        public string? SignInConnectionName { get; init; }
        public string? RequiredAcr { get; init; }
        public string? RequiredAmr { get; init; }
    }

    /// <summary>The workspace when this actor is an active member, with the first reason that blocks authorizing this client there.</summary>
    private async Task<Candidate[]> CandidatesAsync(CorfedoDbContext db, CurrentSession session, Guid tenantId, string clientId,
        IReadOnlyList<string> requested, string resource, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var installation = await db.Installations.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        var rows = await (from membership in db.AcrossTenants(db.Memberships).AsNoTracking()
            join tenant in db.AcrossTenants(db.Tenants).AsNoTracking() on membership.TenantId equals tenant.TenantId
            where membership.ActorId == session.Reference.ActorId && membership.State == MembershipState.Active
                && tenant.State == TenantState.Active && tenant.TenantId == tenantId
            select new { tenant.TenantId, tenant.Name }).ToArrayAsync(cancellationToken);
        var result = new List<Candidate>();
        foreach (var row in rows)
        {
            var policy = await db.AcrossTenants(db.ClientPolicies).AsNoTracking()
                .SingleOrDefaultAsync(x => x.TenantId == row.TenantId, cancellationToken);
            var (age, lifetime, inactivity) = options.Human.Effective(policy);
            var logins = await (from allowed in db.AcrossTenants(db.TenantSignInConnections)
                                join connection in db.AcrossTenants(db.SignInConnections)
                                    on new { allowed.TenantId, allowed.ConnectionId } equals new { connection.TenantId, connection.ConnectionId }
                                where allowed.TenantId == row.TenantId && connection.State == SignInConnectionState.Enabled
                                orderby allowed.Preferred descending, connection.Name, connection.ConnectionId
                                select new { connection.ConnectionId, connection.Name }).ToArrayAsync(cancellationToken);
            var loginIds = logins.Select(x => x.ConnectionId).ToArray();

            ClientConnectionDenial? deny = null;
            if (installation is { SingleTenant: true } && row.TenantId != installation.DefaultTenantId)
            {
                deny = ClientConnectionDenial.TenantUnavailable;
            }
            else if (WorkspaceClientPolicy.Denial(policy, clientId, resource, await WorkspaceClientPolicy.InSelectedGroupAsync(db, policy, row.TenantId,
                         session.Reference.ActorId, WorkspaceResources.Channel(resource), cancellationToken)) is { } policyDenial)
            {
                deny = policyDenial;
            }
            else if (!loginIds.Contains(session.Reference.ConnectionId))
            {
                deny = ClientConnectionDenial.UpstreamUnavailable;
            }
            else if (session.UpstreamAuthenticatedAt is not { } authenticated || authenticated + age <= now)
            {
                deny = ClientConnectionDenial.AuthenticationTooOld;
            }
            else if (!ClientConnectionAuthority.EvidenceSatisfies(new ClientConnection
            {
                AuthenticationContextClass = session.UpstreamAcr,
                AuthenticationMethods = session.UpstreamAmr.ToArray(),
            }, policy))
            {
                deny = ClientConnectionDenial.PolicyUnsatisfied;
            }

            var consents = deny is null
                ? await db.AcrossTenants(db.ClientConsents).AsNoTracking()
                    .Where(x => x.TenantId == row.TenantId && x.ActorId == session.Reference.ActorId && x.ClientId == clientId
                        && x.Resource == resource && x.RevokedAt == null && x.Capabilities.Length >= requested.Count).ToListAsync(cancellationToken)
                : [];
            var reusable = consents.Any(x => requested.All(scope => x.Capabilities.Contains(scope, StringComparer.Ordinal)));
            result.Add(new()
            {
                TenantId = row.TenantId,
                Name = row.Name,
                ConsentReusable = reusable,
                Deny = deny,
                AllowedAge = age,
                AllowedLifetime = lifetime,
                AllowedInactivity = inactivity,
                LoginConnections = loginIds,
                SignInConnectionName = logins.FirstOrDefault(x => x.ConnectionId == session.Reference.ConnectionId)?.Name,
                RequiredAcr = policy?.RequiredAuthenticationContextClass,
                RequiredAmr = policy?.RequiredAuthenticationMethod,
            });
        }

        return result.ToArray();
    }

    private static bool NeedsAuthentication(ClientConnectionDenial? denial) =>
        denial is ClientConnectionDenial.UpstreamUnavailable or ClientConnectionDenial.AuthenticationTooOld or ClientConnectionDenial.PolicyUnsatisfied;

    private static (IReadOnlyList<string> Scopes, string Resource) ValidateRequest(OpenIddictRequest request, RequestHost host)
    {
        var resources = request.GetResources().ToArray();
        var scopes = request.GetScopes().Distinct().ToArray();
        // Every distinct scope is a known capability or offline_access, so there are at most all capabilities plus one, and at least one
        // capability is required.
        if (host.Kind != RequestHostKind.Workspace || request.ClientId is null || !request.IsAuthorizationCodeFlow() || resources.Length != 1
            || (resources[0] != WorkspaceResources.Api(host.Origin).AbsoluteUri && resources[0] != WorkspaceResources.Mcp(host.Origin).AbsoluteUri)
            || scopes.Length == 0 || scopes.Length > Corfedo.Contracts.Identity.ClientScopes.All.Count + 1
            || scopes.Any(x => !Corfedo.Contracts.Identity.ClientScopes.IsKnown(x) && x != Scopes.OfflineAccess)
            || !scopes.Any(Corfedo.Contracts.Identity.ClientScopes.IsKnown))
        {
            throw new OperationFailure(FailureCode.InvalidArgument, "One resource of this workspace and supported capabilities are required.");
        }

        return (scopes, resources[0]);
    }

    private InteractionState RequireInteraction(SessionReference session, OpenIddictRequest request, string interaction)
    {
        var state = Unprotect(interaction);
        if (state is null || state.ExpiresAt <= time.GetUtcNow() || state.SessionId != session.SessionId || state.RequestHash != Hash(request))
        {
            throw new OperationFailure(FailureCode.InvalidArgument, "The authorization form is not valid for this request.");
        }

        return state;
    }

    private InteractionState? Unprotect(string value)
    {
        try
        {
            return JsonSerializer.Deserialize<InteractionState>(protection.CreateProtector(Purpose).Unprotect(value));
        }
        catch (Exception error) when (error is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    private static string Hash(OpenIddictRequest request) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
        request.ClientId, request.RedirectUri, request.CodeChallenge, request.Scope, string.Join(' ', request.GetResources()), request.State, request.Nonce))));
}
