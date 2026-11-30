using Corfedo.Data.Configuration;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Execution;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;

namespace Corfedo.Data.Context;

public partial class CorfedoDbContext
{
    public DbSet<ClientConnectionRepository> ClientConnectionRepositories => Set<ClientConnectionRepository>();
    public DbSet<ClientConnection> ClientConnections => Set<ClientConnection>();
    public DbSet<ClientConsent> ClientConsents => Set<ClientConsent>();
    public DbSet<TenantClientPolicy> ClientPolicies => Set<TenantClientPolicy>();
    public DbSet<TenantClientPolicyGroup> ClientPolicyGroups => Set<TenantClientPolicyGroup>();
    public DbSet<ClientAssertionUse> ClientAssertionUses => Set<ClientAssertionUse>();
    public DbSet<DpopProofUse> DpopProofUses => Set<DpopProofUse>();
    public DbSet<ClientRegistrationWindow> ClientRegistrationWindows => Set<ClientRegistrationWindow>();
    public DbSet<AuthorizationInteractionUse> AuthorizationInteractionUses => Set<AuthorizationInteractionUse>();

    /// <summary>
    /// Connections visible to the current scope: a scope bound to a tenant, an actor's or a system one, keeps its tenant filter; trusted
    /// identity and unbound system scopes name connections by explicit predicate and read across tenants.
    /// </summary>
    public IQueryable<ClientConnection> ClientConnectionsInScope() => InScope(ClientConnections);

    /// <summary>
    /// Identifiers of framework authorizations whose protocol status is valid, within the current scope's visibility. A tenant scope
    /// sees only the authorizations of its own tenant's connections.
    /// </summary>
    public IQueryable<Guid> ValidAuthorizationIds() => Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>()
        .Where(x => x.Status == OpenIddict.Abstractions.OpenIddictConstants.Statuses.Valid).Select(x => x.Id);

    /// <summary>Registers the OAuth framework entities. They are written only by the framework and read by trusted identity scopes.</summary>
    private void ApplyOAuthFrameworkModel(ModelBuilder model)
    {
        model.UseOpenIddict<Guid>();
        FrameworkTable<OpenIddictEntityFrameworkCoreApplication<Guid>>(model, "applications");
        model.Entity<OpenIddictEntityFrameworkCoreApplication<Guid>>().Property(x => x.ClientId).HasMaxLength(Configuration.OAuth.ClientAuthorizationConfiguration.ClientIdLength);
        FrameworkTable<OpenIddictEntityFrameworkCoreAuthorization<Guid>>(model, "authorizations");
        FrameworkTable<OpenIddictEntityFrameworkCoreScope<Guid>>(model, "scopes");
        FrameworkTable<OpenIddictEntityFrameworkCoreToken<Guid>>(model, "tokens");
        // Cached authorization requests are deleted once expired, without scanning the other tokens.
        model.Entity<OpenIddictEntityFrameworkCoreToken<Guid>>().HasIndex(x => x.ExpirationDate).HasDatabaseName("IX_tokens_request_ExpirationDate")
            .HasFilter($"\"Type\" = '{OpenIddict.Abstractions.OpenIddictConstants.TokenTypeIdentifiers.Private.RequestToken}'");
    }

    private void FrameworkTable<T>(ModelBuilder model, string table) where T : class
    {
        var entity = model.Entity<T>();
        entity.ToTable(table, "oauth");
        entity.Classify(PersistenceClassification.FrameworkOwned);
    }

    // Trusted identity operations read framework rows. A tenant scope reads only the credentials of its own tenant's connections,
    // which lets a tenant-scoped operation use the framework managers for exactly those rows.
    private void ApplyOAuthFilters(ModelBuilder model)
    {
        model.Entity<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().HasQueryFilter(CorfedoQueryFilters.IdentityAccess,
            x => CanReadIdentity || ClientConnections.Any(c => c.AuthorizationId == x.Id));
        model.Entity<OpenIddictEntityFrameworkCoreToken<Guid>>().HasQueryFilter(CorfedoQueryFilters.IdentityAccess,
            x => CanReadIdentity || (x.Authorization != null && ClientConnections.Any(c => c.AuthorizationId == x.Authorization.Id)));
        model.Entity<OpenIddictEntityFrameworkCoreApplication<Guid>>().HasQueryFilter(CorfedoQueryFilters.IdentityAccess, _ => CanReadIdentity);
        model.Entity<OpenIddictEntityFrameworkCoreScope<Guid>>().HasQueryFilter(CorfedoQueryFilters.IdentityAccess, _ => CanReadIdentity);
        model.Entity<ClientConnection>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ClientConnectionRepository>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<ClientConsent>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TenantClientPolicy>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TenantClientPolicyGroup>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<AuthorizationInteractionUse>().HasQueryFilter(CorfedoQueryFilters.IdentityAccess, x => CanReadIdentity);
        model.Entity<DpopProofUse>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess,
            x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<ClientAssertionUse>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess,
            x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<ClientRegistrationWindow>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess,
            x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
    }
}
