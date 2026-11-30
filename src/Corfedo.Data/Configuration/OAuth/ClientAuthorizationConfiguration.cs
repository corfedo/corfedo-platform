using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OpenIddict.EntityFrameworkCore.Models;

namespace Corfedo.Data.Configuration.OAuth;

public sealed class ClientAuthorizationConfiguration : IEntityTypeConfiguration<ClientConnection>, IEntityTypeConfiguration<ClientConnectionRepository>,
    IEntityTypeConfiguration<ClientConsent>, IEntityTypeConfiguration<ClientRegistrationWindow>,
    IEntityTypeConfiguration<TenantClientPolicy>, IEntityTypeConfiguration<TenantClientPolicyGroup>, IEntityTypeConfiguration<DpopProofUse>, IEntityTypeConfiguration<ClientAssertionUse>, IEntityTypeConfiguration<AuthorizationInteractionUse>
{
    // Client ID Metadata Document URLs; the framework application column has the same bound.
    public const int ClientIdLength = 512;

    public void Configure(EntityTypeBuilder<ClientConnection> b)
    {
        b.ToTable("client_connections", "oauth", t =>
        {
            t.HasCheckConstraint("client_connection_revision_positive", "\"Revision\" > 0");
            t.HasCheckConstraint("client_connection_repository_selection", "\"RepositorySelection\" IN (0, 1)");
            t.HasCheckConstraint("client_connection_kind", "\"Kind\" IN (0, 1)");
            t.HasCheckConstraint("client_connection_label", "(\"Kind\" = 0 AND \"Label\" IS NULL) OR (\"Kind\" = 1 AND char_length(\"Label\") BETWEEN 1 AND 100 AND \"Label\" IS NOT NULL)");
            t.HasCheckConstraint("client_connection_interactive_expiry", "\"Kind\" = 1 OR \"AbsoluteExpiresAt\" IS NOT NULL");
            t.HasCheckConstraint("client_connection_dpop_binding", "\"Kind\" = 0 OR \"DpopJkt\" IS NULL");
            t.HasCheckConstraint("client_connection_allowed_networks",
                "\"AllowedNetworks\" IS NULL OR \"Kind\" = 1 AND cardinality(\"AllowedNetworks\") BETWEEN 1 AND 32");
        });

        b.HasKey(x => x.ClientConnectionId);
        b.HasAlternateKey(x => new { x.TenantId, x.ClientConnectionId });
        b.HasIndex(x => x.AuthorizationId).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.ActorId, x.Kind });

        b.Property(x => x.AllowedNetworks).HasColumnType("cidr[]");

        b.HasIndex(x => x.ClientId).IsUnique().HasFilter("\"Kind\" = 1");
        b.HasIndex(x => x.AbsoluteExpiresAt);

        b.Property(x => x.ClientId).HasMaxLength(ClientIdLength);
        b.Property(x => x.Label).HasMaxLength(100);
        b.Property(x => x.DpopJkt).HasMaxLength(43);
        b.Property(x => x.Resource).HasMaxLength(512);
        b.Property(x => x.AuthenticationContextClass).HasMaxLength(200);

        b.HasOne<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().WithMany().HasForeignKey(x => x.AuthorizationId)
            .OnDelete(DeleteBehavior.Cascade);
        b.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);

        foreach (var name in new[]
        {
            nameof(ClientConnection.AuthorizationId),
            nameof(ClientConnection.ActorId),
            nameof(ClientConnection.ClientId),
            nameof(ClientConnection.RepositorySelection),
            nameof(ClientConnection.Resource),
            nameof(ClientConnection.Kind),
            nameof(ClientConnection.CapabilityCeiling),
            nameof(ClientConnection.UpstreamConnectionId),
            nameof(ClientConnection.UpstreamIdentityRevision),
            nameof(ClientConnection.AuthenticatedAt),
            nameof(ClientConnection.AuthenticationContextClass),
            nameof(ClientConnection.AuthenticationMethods),
            nameof(ClientConnection.CreatedAt),
            nameof(ClientConnection.AbsoluteExpiresAt),
            nameof(ClientConnection.AuthenticationExpiresAt),
            nameof(ClientConnection.CreatedByActorId),
            nameof(ClientConnection.Label)
        })
            b.Property(name).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.HasAnnotation(PersistencePolicy.IdentityWritable, true);

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<ClientConnectionRepository> b)
    {
        b.ToTable("client_connection_repositories", "oauth");
        b.HasKey(x => new { x.TenantId, x.ClientConnectionId, x.RepositoryId });
        b.HasOne<ClientConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ClientConnectionId })
            .HasPrincipalKey(x => new { x.TenantId, x.ClientConnectionId }).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Corfedo.Data.Entities.Catalog.Repository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId }).OnDelete(DeleteBehavior.Restrict);
        b.HasAnnotation(PersistencePolicy.IdentityWritable, true);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<ClientConsent> b)
    {
        b.ToTable("client_consents", "oauth");
        b.HasKey(x => x.ConsentId);
        b.HasIndex(x => new { x.TenantId, x.ActorId, x.ClientId, x.Resource });
        b.Property(x => x.ClientId).HasMaxLength(ClientIdLength);
        b.Property(x => x.Resource).HasMaxLength(512);
        b.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);
        b.HasAnnotation(PersistencePolicy.IdentityWritable, true);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<TenantClientPolicy> b)
    {
        b.ToTable("tenant_client_policies", "oauth", t =>
        {
            t.HasCheckConstraint("tenant_client_policy_revision_positive", "\"Revision\" > 0");
            t.HasCheckConstraint("tenant_personal_api_key_policy", "\"PersonalApiKeys\" IN (0, 1, 2)");
            t.HasCheckConstraint("tenant_personal_api_key_lifetime", "\"PersonalApiKeyMaxLifetimeSeconds\" IS NULL OR \"PersonalApiKeyMaxLifetimeSeconds\" BETWEEN 1 AND 315360000");
            t.HasCheckConstraint("tenant_service_api_key_lifetime", "\"ServiceApiKeyMaxLifetimeSeconds\" IS NULL OR \"ServiceApiKeyMaxLifetimeSeconds\" BETWEEN 1 AND 315360000");
            t.HasCheckConstraint("tenant_mcp_clients", "\"McpClients\" IN (0, 1) AND (\"McpClients\" = 1 OR cardinality(\"SelectedMcpClients\") = 0)");
            t.HasCheckConstraint("tenant_channel_access", "\"ApiAccess\" IN (0, 1, 2) AND \"McpAccess\" IN (0, 1, 2)");
        });

        b.HasKey(x => x.TenantId);

        b.HasOne<Tenant>().WithOne().HasForeignKey<TenantClientPolicy>(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);

        b.Property(x => x.Revision).IsConcurrencyToken();

        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<TenantClientPolicyGroup> b)
    {
        b.ToTable("tenant_client_policy_groups", "oauth", t => t.HasCheckConstraint("tenant_client_policy_group_channel", "\"Channel\" IN (0, 1)"));
        b.HasKey(x => new { x.TenantId, x.Channel, x.GroupId });
        b.HasOne<TenantClientPolicy>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Group>().WithMany().HasForeignKey(x => new { x.TenantId, x.GroupId })
            .HasPrincipalKey(x => new { x.TenantId, x.GroupId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<AuthorizationInteractionUse> b)
    {
        b.ToTable("authorization_interaction_uses", "oauth");
        b.HasKey(x => x.InteractionId);
        b.HasIndex(x => x.ExpiresAt);
        b.Classify(PersistenceClassification.InstallationIdentity);
    }

    public void Configure(EntityTypeBuilder<ClientAssertionUse> b)
    {
        b.ToTable("client_assertion_uses", "oauth");
        b.HasKey(x => new { x.ClientId, x.Jti });
        b.Property(x => x.ClientId).HasMaxLength(ClientIdLength);
        b.Property(x => x.Jti).HasMaxLength(128);
        b.HasIndex(x => x.ExpiresAt);
        b.Classify(PersistenceClassification.InstallationOperational);
    }

    public void Configure(EntityTypeBuilder<ClientRegistrationWindow> b)
    {
        b.ToTable("client_registration_windows", "oauth", t => t.HasCheckConstraint("client_registration_window_count", "\"Count\" > 0"));
        b.HasKey(x => x.WindowStart);
        b.Classify(PersistenceClassification.InstallationOperational);
    }

    public void Configure(EntityTypeBuilder<DpopProofUse> b)
    {
        b.ToTable("dpop_proof_uses", "oauth");
        b.HasKey(x => new { x.Jkt, x.Jti });
        b.Property(x => x.Jkt).HasMaxLength(43);
        b.Property(x => x.Jti).HasMaxLength(128);
        b.HasIndex(x => x.ExpiresAt);
        b.Classify(PersistenceClassification.InstallationOperational);
    }

}
